using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using StangaNetLib.Backup.Abstractions;
using StangaNetLib.Backup.Extensions;
using StangaNetLib.Backup.Models;
using StangaNetLib.Core.Common;
using StangaNetLib.Cryptography.Abstractions;
using StangaNetLib.SchemaRegistry.Extensions;

namespace StangaNetLib.Backup.Tests;

public sealed class BackupServiceEdgeCaseTests : IDisposable
{
    private const string Pass = "edge-pass";
    private readonly string _dir;

    public BackupServiceEdgeCaseTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "sn-bak-edge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private string NewPath(string name = "backup.snbak") => Path.Combine(_dir, name);

    private static async Task<ServiceProvider> BuildAsync(
        IBackupPartExporter exporter,
        IBackupPartImporter importer,
        bool registerSchemas = true)
    {
        var services = new ServiceCollection();
        services.AddSingleton(exporter);
        services.AddSingleton(importer);
        if (registerSchemas)
            services.AddStangaNetLibInMemorySchemaRegistry();
        services.AddStangaNetLibBackup();
        var sp = services.BuildServiceProvider();
        if (registerSchemas)
            await sp.AddStangaNetLibBackupManifestSchemasAsync();
        return sp;
    }

    private static Task<ServiceProvider> BuildAsync(params (string Id, string Type, string Text, string? Checksum)[] parts)
        => BuildAsync(new MultiPartExporter(parts), new RecordingImporter());

    [Fact]
    public async Task MultiPart_RoundTrip_ShouldRestoreEveryPartInOrder()
    {
        await using var sp = await BuildAsync(
            ("db", "database", "rows", null),
            ("files", "blobs", "binary-ish", null),
            ("settings", "config", "{\"a\":1}", null));
        var service = sp.GetRequiredService<IBackupService>();
        var importer = (RecordingImporter)sp.GetRequiredService<IBackupPartImporter>();
        var path = NewPath();

        (await service.CreateBackupAsync(path, Pass, "App")).IsSuccess.Should().BeTrue();
        (await service.RestoreBackupAsync(path, Pass)).IsSuccess.Should().BeTrue();

        importer.Imported.Select(p => p.Id).Should().Equal("db", "files", "settings");
        importer.Imported.Select(p => p.Type).Should().Equal("database", "blobs", "config");
        importer.Imported.Select(p => Encoding.UTF8.GetString(p.Bytes)).Should().Equal("rows", "binary-ish", "{\"a\":1}");
        importer.Imported.Should().OnlyContain(p => p.Checksum != null && p.Checksum.Length == 64);
    }

    [Fact]
    public async Task Metadata_ShouldReportCountsSizesAndVersion()
    {
        await using var sp = await BuildAsync(("a", "t", "12345", null), ("b", "t", "678", null));
        var service = sp.GetRequiredService<IBackupService>();
        var path = NewPath();
        var before = DateTimeOffset.UtcNow.AddSeconds(-5);

        await service.CreateBackupAsync(path, Pass, "MetaApp");
        var meta = await service.GetBackupMetadataAsync(path, Pass);

        meta.IsSuccess.Should().BeTrue();
        meta.Value!.Product.Should().Be("MetaApp");
        meta.Value.ItemCount.Should().Be(2);
        meta.Value.TotalSizeBytes.Should().Be(8);
        meta.Value.SchemaVersion.Should().Be("1.0.0");
        meta.Value.ExportedAt.Should().BeAfter(before);
    }

    [Fact]
    public async Task Create_ShouldWriteSnenEnvelope_WithoutPlaintext()
    {
        await using var sp = await BuildAsync(("db", "t", "VERY-SECRET-PAYLOAD", null));
        var path = NewPath();

        await sp.GetRequiredService<IBackupService>().CreateBackupAsync(path, Pass, "App");

        var bytes = await File.ReadAllBytesAsync(path);
        Encoding.ASCII.GetString(bytes, 0, 4).Should().Be("SNEN");
        Encoding.UTF8.GetString(bytes).Should().NotContain("VERY-SECRET-PAYLOAD");
    }

    [Fact]
    public async Task Create_ShouldCreateMissingDirectories()
    {
        await using var sp = await BuildAsync(("db", "t", "x", null));
        var path = Path.Combine(_dir, "nested", "deeper", "b.snbak");

        (await sp.GetRequiredService<IBackupService>().CreateBackupAsync(path, Pass, "App")).IsSuccess.Should().BeTrue();

        File.Exists(path).Should().BeTrue();
    }

    [Theory]
    [InlineData("", Pass, "App", "Validation.Path")]
    [InlineData("  ", Pass, "App", "Validation.Path")]
    [InlineData("x.snbak", "", "App", "Validation.Passphrase")]
    [InlineData("x.snbak", Pass, " ", "Validation.Product")]
    public async Task Create_InvalidArguments_ShouldFailValidation(string path, string passphrase, string product, string code)
    {
        await using var sp = await BuildAsync(("db", "t", "x", null));
        var resolved = string.IsNullOrWhiteSpace(path) ? path : NewPath(path);

        var result = await sp.GetRequiredService<IBackupService>().CreateBackupAsync(resolved, passphrase, product);

        result.IsFailure.Should().BeTrue();
        result.Error.Code.Should().Be(code);
    }

    [Fact]
    public async Task Create_ExporterFailure_ShouldPropagateAsInternalError()
    {
        await using var sp = await BuildAsync(new FailingExporter(), new RecordingImporter());
        var path = NewPath();

        var result = await sp.GetRequiredService<IBackupService>().CreateBackupAsync(path, Pass, "App");

        result.IsFailure.Should().BeTrue();
        result.Error.Type.Should().Be(ErrorType.Internal);
        result.Error.Description.Should().Contain("disk offline");
        File.Exists(path).Should().BeFalse();
    }

    [Theory]
    [InlineData("verify")]
    [InlineData("metadata")]
    [InlineData("restore")]
    public async Task Operations_MissingFile_ShouldReturnNotFound(string operation)
    {
        await using var sp = await BuildAsync(("db", "t", "x", null));
        var service = sp.GetRequiredService<IBackupService>();
        var path = NewPath("ghost.snbak");

        Error error = operation switch
        {
            "verify" => (await service.VerifyBackupAsync(path, Pass)).Error,
            "metadata" => (await service.GetBackupMetadataAsync(path, Pass)).Error,
            _ => (await service.RestoreBackupAsync(path, Pass)).Error
        };

        error.Type.Should().Be(ErrorType.NotFound);
    }

    [Fact]
    public async Task Verify_BlankArguments_ShouldFailValidation()
    {
        await using var sp = await BuildAsync(("db", "t", "x", null));
        var service = sp.GetRequiredService<IBackupService>();

        (await service.VerifyBackupAsync(" ", Pass)).Error.Code.Should().Be("Validation.Path");
        (await service.VerifyBackupAsync(NewPath(), "")).Error.Code.Should().Be("Validation.Passphrase");
    }

    [Fact]
    public async Task Verify_FileThatIsNotAnEnvelope_ShouldFailIntegrity()
    {
        await using var sp = await BuildAsync(("db", "t", "x", null));
        var path = NewPath("plain.snbak");
        await File.WriteAllTextAsync(path, "this is not an encrypted backup");

        var result = await sp.GetRequiredService<IBackupService>().VerifyBackupAsync(path, Pass);

        result.IsFailure.Should().BeTrue();
        result.Error.Code.Should().Be("Validation.Integrity");
    }

    [Fact]
    public async Task Verify_WrongPassphrase_ShouldFailIntegrity_AndNotImport()
    {
        await using var sp = await BuildAsync(("db", "t", "x", null));
        var service = sp.GetRequiredService<IBackupService>();
        var importer = (RecordingImporter)sp.GetRequiredService<IBackupPartImporter>();
        var path = NewPath();
        await service.CreateBackupAsync(path, Pass, "App");

        (await service.VerifyBackupAsync(path, "nope")).Error.Code.Should().Be("Validation.Integrity");
        (await service.RestoreBackupAsync(path, "nope")).IsFailure.Should().BeTrue();
        importer.Imported.Should().BeEmpty();
    }

    [Fact]
    public async Task Verify_ExporterSuppliedWrongChecksum_ShouldFailChecksum_AndBlockRestore()
    {
        await using var sp = await BuildAsync(("db", "t", "payload", new string('0', 64)));
        var service = sp.GetRequiredService<IBackupService>();
        var importer = (RecordingImporter)sp.GetRequiredService<IBackupPartImporter>();
        var path = NewPath();
        (await service.CreateBackupAsync(path, Pass, "App")).IsSuccess.Should().BeTrue();

        var verify = await service.VerifyBackupAsync(path, Pass);

        verify.IsFailure.Should().BeTrue();
        verify.Error.Code.Should().Be("Validation.Checksum");
        (await service.RestoreBackupAsync(path, Pass)).Error.Code.Should().Be("Validation.Checksum");
        importer.Imported.Should().BeEmpty();
    }

    [Fact]
    public async Task Verify_DecryptableButNotZip_ShouldFailManifest()
    {
        await using var sp = await BuildAsync(("db", "t", "x", null));
        var path = NewPath("garbage.snbak");
        await WriteEncryptedAsync(sp, path, Encoding.UTF8.GetBytes("not a zip archive"));

        var result = await sp.GetRequiredService<IBackupService>().VerifyBackupAsync(path, Pass);

        result.IsFailure.Should().BeTrue();
        result.Error.Code.Should().Be("Validation.Manifest");
    }

    [Fact]
    public async Task Verify_ZipWithoutManifest_ShouldFailManifest()
    {
        await using var sp = await BuildAsync(("db", "t", "x", null));
        var path = NewPath("nomanifest.snbak");
        await WriteEncryptedAsync(sp, path, BuildZip(("parts/db", "x")));

        var result = await sp.GetRequiredService<IBackupService>().VerifyBackupAsync(path, Pass);

        result.Error.Code.Should().Be("Validation.Manifest");
    }

    [Fact]
    public async Task Verify_ManifestViolatingSchema_ShouldFail()
    {
        await using var sp = await BuildAsync(("db", "t", "x", null));
        var path = NewPath("badschema.snbak");
        await WriteEncryptedAsync(sp, path, BuildZip(("manifest.json", "{\"items\":[]}")));

        var result = await sp.GetRequiredService<IBackupService>().VerifyBackupAsync(path, Pass);

        result.IsFailure.Should().BeTrue();
    }

    [Fact]
    public async Task Verify_WithoutSchemaRegistry_ShouldFailWithGuidance()
    {
        await using var withSchemas = await BuildAsync(("db", "t", "x", null));
        var path = NewPath();
        await withSchemas.GetRequiredService<IBackupService>().CreateBackupAsync(path, Pass, "App");

        await using var noSchemas = await BuildAsync(
            new MultiPartExporter([("db", "t", "x", null)]), new RecordingImporter(), registerSchemas: false);

        var result = await noSchemas.GetRequiredService<IBackupService>().VerifyBackupAsync(path, Pass);

        result.IsFailure.Should().BeTrue();
        result.Error.Code.Should().Be("Validation.SchemaValidator");
    }

    [Fact]
    public async Task Restore_ImporterFailure_ShouldPropagate()
    {
        await using var sp = await BuildAsync(
            new MultiPartExporter([("db", "t", "x", null)]),
            new RecordingImporter(Result.Failure(Error.Conflict("Import.Busy", "target is locked"))));
        var service = sp.GetRequiredService<IBackupService>();
        var path = NewPath();
        await service.CreateBackupAsync(path, Pass, "App");

        var result = await service.RestoreBackupAsync(path, Pass);

        result.IsFailure.Should().BeTrue();
        result.Error.Code.Should().Be("Import.Busy");
    }

    [Fact]
    public async Task Create_SamePartsTwice_ShouldProduceDifferentFiles()
    {
        await using var sp = await BuildAsync(("db", "t", "x", null));
        var service = sp.GetRequiredService<IBackupService>();

        await service.CreateBackupAsync(NewPath("1.snbak"), Pass, "App");
        await service.CreateBackupAsync(NewPath("2.snbak"), Pass, "App");

        (await File.ReadAllBytesAsync(NewPath("1.snbak")))
            .Should().NotEqual(await File.ReadAllBytesAsync(NewPath("2.snbak")));
    }

    private static async Task WriteEncryptedAsync(IServiceProvider sp, string path, byte[] plaintext)
    {
        var encryption = sp.GetRequiredService<IAtRestEncryptionService>();
        var envelope = encryption.EncryptBlob(plaintext, Pass);
        envelope.IsSuccess.Should().BeTrue();
        await File.WriteAllBytesAsync(path, envelope.Value!);
    }

    private static byte[] BuildZip(params (string Name, string Text)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
        }

        return ms.ToArray();
    }

    private sealed class MultiPartExporter(IReadOnlyList<(string Id, string Type, string Text, string? Checksum)> parts)
        : IBackupPartExporter
    {
        public Task<Result<IReadOnlyList<BackupPart>>> ExportAsync(CancellationToken cancellationToken = default)
        {
            IReadOnlyList<BackupPart> list = parts
                .Select(p => new BackupPart
                {
                    Id = p.Id,
                    Type = p.Type,
                    Content = new MemoryStream(Encoding.UTF8.GetBytes(p.Text), writable: false),
                    Checksum = p.Checksum
                })
                .ToList();
            return Task.FromResult(Result<IReadOnlyList<BackupPart>>.Success(list));
        }
    }

    private sealed class FailingExporter : IBackupPartExporter
    {
        public Task<Result<IReadOnlyList<BackupPart>>> ExportAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Result<IReadOnlyList<BackupPart>>.Failure(Error.Internal("disk offline")));
    }

    private sealed class RecordingImporter(Result? outcome = null) : IBackupPartImporter
    {
        public List<(string Id, string Type, byte[] Bytes, string? Checksum)> Imported { get; } = [];

        public async Task<Result> ImportAsync(IReadOnlyList<BackupPart> parts, CancellationToken cancellationToken = default)
        {
            if (outcome is { IsFailure: true })
                return outcome;

            foreach (var part in parts)
            {
                using var ms = new MemoryStream();
                await part.Content.CopyToAsync(ms, cancellationToken);
                Imported.Add((part.Id, part.Type, ms.ToArray(), part.Checksum));
            }

            return Result.Success();
        }
    }
}
