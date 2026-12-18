using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using StangaNetLib.Backup.Abstractions;
using StangaNetLib.Backup.Extensions;
using StangaNetLib.Backup.Implementations;
using StangaNetLib.Backup.Models;
using StangaNetLib.Core.Common;
using StangaNetLib.Cryptography.Abstractions;
using StangaNetLib.SchemaRegistry.Extensions;
using StangaNetLib.SchemaRegistry.Manifests;

namespace StangaNetLib.Backup.Tests;

/// <summary>
/// Regression tests: part ids that sanitize to the same ZIP entry name (e.g. "a/b" and "a_b")
/// must not produce a backup that can be created but never verified or restored.
/// </summary>
public sealed class BackupPartIdCollisionTests : IDisposable
{
    private const string Pass = "collision-pass";
    private readonly string _dir;

    public BackupPartIdCollisionTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "sn-bak-collide-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private static async Task<(ServiceProvider Sp, CollectingImporter Importer)> BuildAsync(params (string Id, string Text)[] parts)
    {
        var importer = new CollectingImporter();
        var services = new ServiceCollection();
        services.AddSingleton<IBackupPartExporter>(new FixedExporter(parts));
        services.AddSingleton<IBackupPartImporter>(importer);
        services.AddStangaNetLibInMemorySchemaRegistry();
        services.AddStangaNetLibBackup();
        var sp = services.BuildServiceProvider();
        await sp.AddStangaNetLibBackupManifestSchemasAsync();
        return (sp, importer);
    }

    [Theory]
    [InlineData("a/b", "a_b")]
    [InlineData("a\\b", "a_b")]
    [InlineData("x/y", "x\\y")]
    [InlineData("db:main", "db_main")]
    public async Task IdsSanitizingToSameName_ShouldRoundTripBothParts(string first, string second)
    {
        var (sp, importer) = await BuildAsync((first, "FIRST"), (second, "SECOND"));
        await using var _ = sp;
        var service = sp.GetRequiredService<IBackupService>();
        var path = Path.Combine(_dir, "b.snbak");

        (await service.CreateBackupAsync(path, Pass, "App")).IsSuccess.Should().BeTrue();
        (await service.VerifyBackupAsync(path, Pass)).IsSuccess.Should().BeTrue();
        (await service.RestoreBackupAsync(path, Pass)).IsSuccess.Should().BeTrue();

        importer.Imported.Should().Equal(
            (first, "FIRST"),
            (second, "SECOND"));
    }

    [Fact]
    public async Task DuplicatePartIds_ShouldBeRejectedAtCreate_AndWriteNoFile()
    {
        var (sp, _) = await BuildAsync(("db", "one"), ("db", "two"));
        await using var _ = sp;
        var path = Path.Combine(_dir, "dup.snbak");

        var result = await sp.GetRequiredService<IBackupService>().CreateBackupAsync(path, Pass, "App");

        result.IsFailure.Should().BeTrue();
        result.Error.Code.Should().Be("Validation.Part");
        result.Error.Description.Should().Contain("'db'");
        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    public async Task ZipEntries_ShouldBeUniqueAndOrdinalPrefixed()
    {
        var parts = new List<BackupPart>
        {
            new() { Id = "a/b", Type = "t", Content = new MemoryStream("1"u8.ToArray()) },
            new() { Id = "a_b", Type = "t", Content = new MemoryStream("2"u8.ToArray()) },
        };

        var (zip, manifest) = await BackupArchiveFormat.BuildZipAsync("App", parts, CancellationToken.None);

        manifest.Items.Select(i => i.Path).Should().Equal("parts/0000-a_b", "parts/0001-a_b");
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        archive.Entries.Select(e => e.FullName).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task LegacyArchive_WithUnprefixedEntryNames_ShouldStillRestore()
    {
        var (sp, importer) = await BuildAsync(("unused", "x"));
        await using var _ = sp;
        var path = Path.Combine(_dir, "legacy.snbak");

        // Archive layout written by Backup 1.0.0: entries named "parts/<sanitized id>".
        var payload = "legacy-payload"u8.ToArray();
        var manifest = new BackupManifest
        {
            SchemaVersion = BackupManifestSubjects.Version100,
            ExportedAt = DateTimeOffset.UtcNow,
            Product = "LegacyApp",
            Items =
            [
                new BackupManifestItem
                {
                    Type = "database",
                    Id = "db",
                    Path = "parts/db",
                    Checksum = BackupArchiveFormat.ComputeSha256Hex(payload),
                    SizeBytes = payload.Length
                }
            ],
            Encryption = new BackupManifestEncryption { Algorithm = "AES-256-GCM", Kdf = "PBKDF2-SHA256" }
        };

        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                await using (var s = zip.CreateEntry("parts/db").Open())
                    await s.WriteAsync(payload);
                await using (var s = zip.CreateEntry("manifest.json").Open())
                    await s.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest, BackupArchiveFormat.JsonOptions)));
            }

            var envelope = sp.GetRequiredService<IAtRestEncryptionService>().EncryptBlob(ms.ToArray(), Pass);
            await File.WriteAllBytesAsync(path, envelope.Value!);
        }

        var service = sp.GetRequiredService<IBackupService>();
        (await service.VerifyBackupAsync(path, Pass)).IsSuccess.Should().BeTrue();
        (await service.RestoreBackupAsync(path, Pass)).IsSuccess.Should().BeTrue();
        importer.Imported.Should().Equal(("db", "legacy-payload"));
    }

    private sealed class FixedExporter((string Id, string Text)[] parts) : IBackupPartExporter
    {
        public Task<Result<IReadOnlyList<BackupPart>>> ExportAsync(CancellationToken cancellationToken = default)
        {
            IReadOnlyList<BackupPart> list = parts
                .Select(p => new BackupPart
                {
                    Id = p.Id,
                    Type = "t",
                    Content = new MemoryStream(Encoding.UTF8.GetBytes(p.Text), writable: false)
                })
                .ToList();
            return Task.FromResult(Result<IReadOnlyList<BackupPart>>.Success(list));
        }
    }

    private sealed class CollectingImporter : IBackupPartImporter
    {
        public List<(string Id, string Text)> Imported { get; } = [];

        public async Task<Result> ImportAsync(IReadOnlyList<BackupPart> parts, CancellationToken cancellationToken = default)
        {
            foreach (var part in parts)
            {
                using var reader = new StreamReader(part.Content);
                Imported.Add((part.Id, await reader.ReadToEndAsync(cancellationToken)));
            }

            return Result.Success();
        }
    }
}
