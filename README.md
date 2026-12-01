# LUMOS-App-Files

File browser and storage manager for [LUMOS](https://github.com/Open-System-Query/lumos).

[![License: GPL-3.0-only](https://img.shields.io/badge/License-GPL--3.0--only-blue.svg)](LICENSE)

<p>
  <img src="docs/media/preview.png" alt="LUMOS Files" width="280" />
</p>

---

## Features

- Browses directories and user files under `/data/lumos/` with quick jumps to photos, notes, music, and recordings.
- Inspects file metadata, shows inline image thumbnails, previews text and images, and deletes items with confirmation.
- Supports desktop right-click menus and `Ctrl+C` / `Ctrl+X` / `Ctrl+V` copy, cut, and paste for files, folders, and clipboard images.
- Opens supported media and document files in their associated LUMOS apps.

## Manifest

| Field | Value |
| --- | --- |
| **App ID** | `files` |
| **Category** | Utilities |
| **Permissions** | `storage.files`, `storage.media` |
| **SDK Services** | `Display`, `System` |

## Storage

- `/data/lumos/`: browses user storage directories including `Photos`, `notes`, `Music`, and `Recordings`

## Building

Built independently against `LUMOS.Sdk` and packaged as a `.lumos` app:

```sh
# Standalone check
dotnet build Source/LUMOS.App.Files/LUMOS.App.Files.csproj -c Release

# Package and install over USB
ldb pack . ./files.lumos
ldb install ./files.lumos
```

## License

GPL-3.0-only. See [LICENSE](LICENSE).
