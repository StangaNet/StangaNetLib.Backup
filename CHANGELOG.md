# Changelog

All notable changes to **StangaNetLib.Backup** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]


## [1.0.1] - 2026-12-18

### Fixed
- Part ids that sanitize to the same ZIP entry name (e.g. `a/b` and `a_b`) no longer produce a backup that is created successfully but fails verify/restore with `Validation.Checksum`. Entries are now written as `parts/<ordinal>-<sanitized id>`; archives written by 1.0.0 still restore because readers resolve parts through the manifest `path`.
- `CreateBackupAsync` rejects exporters that return duplicate part ids (`Validation.Part`) instead of writing an unrestorable archive.

### Changed
- Update dependencies: `StangaNetLib.Cryptography` 1.1.0 → 1.1.1, `StangaNetLib.SchemaRegistry` 1.1.0 → 1.1.1.
- Update test dependencies and align repository tooling (EditorConfig, .gitattributes, .gitignore, Directory.Build.props).

## [1.0.0] - 2026-10-23

### Added
- Initial release: encrypted portable `.snbak` archives (SNEN + ZIP), versioned backup manifest validated via SchemaRegistry, create/verify/metadata/restore APIs.

[Unreleased]: https://github.com/StangaNet/StangaNetLib.Backup/compare/v1.0.1...HEAD
[1.0.1]: https://github.com/StangaNet/StangaNetLib.Backup/compare/v1.0.0...v1.0.1
[1.0.0]: https://github.com/StangaNet/StangaNetLib.Backup/releases/tag/v1.0.0
