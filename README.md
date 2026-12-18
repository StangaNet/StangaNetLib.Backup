# StangaNetLib.Backup

[![.NET CI](https://github.com/StangaNet/StangaNetLib.Backup/actions/workflows/main.yml/badge.svg)](https://github.com/StangaNet/StangaNetLib.Backup/actions/workflows/main.yml)
![NuGet](https://img.shields.io/badge/nuget-2.0.0-blue)
![.NET](https://img.shields.io/badge/.NET-10.0%20%7C%2011.0-512BD4)

Create, verify, and restore **encrypted portable backups** for self-hosted apps. Archives are SNEN-encrypted ZIP files with a versioned manifest validated by [`StangaNetLib.SchemaRegistry`](https://github.com/StangaNet/StangaNetLib.SchemaRegistry).

## Archive format (`.snbak`)

1. Outer layer: Cryptography **SNEN v1** envelope (user passphrase, PBKDF2 + AES-256-GCM)
2. Inner payload: ZIP containing:
   - `manifest.json` — subject `stanganet.backup.manifest` / `1.0.0`
   - `parts/{id}` — consumer-exported streams with SHA-256 checksums

## Quick Start

```csharp
builder.Services.AddStangaNetLibInMemorySchemaRegistry();
builder.Services.AddSingleton<IBackupPartExporter, MyExporter>();
builder.Services.AddSingleton<IBackupPartImporter, MyImporter>();
builder.Services.AddStangaNetLibBackup(builder.Configuration);

var app = builder.Build();
await app.Services.AddStangaNetLibBackupManifestSchemasAsync();

var backups = app.Services.GetRequiredService<IBackupService>();
await backups.CreateBackupAsync("instance.snbak", passphrase, product: "MyApp");
await backups.VerifyBackupAsync("instance.snbak", passphrase);
await backups.RestoreBackupAsync("instance.snbak", passphrase); // destructive — consumer policy
```

## vs EncryptedStorage

| Library | Role |
|---|---|
| EncryptedStorage | Runtime encrypted blobs for the live app |
| Backup | Portable snapshot of an instance (export/import hooks) |

## Supported frameworks

| Package version | Target frameworks | Status |
|---|---|---|
| 2.x | `net10.0`, `net11.0` | Active |
| 1.x (last: 1.0.1) | `net8.0`, `net9.0`, `net10.0` | Deprecated — no further updates, including security fixes |

.NET 8 and .NET 9 reached end of support on November 10, 2026. Projects that still target them can keep using `StangaNetLib.Backup` 1.0.1; every new release targets .NET 10 and .NET 11 only.

## How it's built

The 1.x line of this library was written by hand. From 2.0.0, it is developed together with several AI models (cloud-hosted and locally-run), and every change is reviewed by the maintainer before a release.

The 2.x line is an experimental environment: Semantic Versioning is respected, but the library is not guaranteed for critical production use. See [AI in StangaNet development](https://github.com/StangaNet/.github/blob/main/AI.md).

## License

Apache-2.0. See [LICENSE](./LICENSE).
