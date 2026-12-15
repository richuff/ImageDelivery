---
name: image-delivery
description: Batch-prepare local JPEG, PNG and static WebP images for delivery using the ImageDelivery MCP server. Use for preset resizing, format conversion, byte limits, SKU naming, CSV acceptance reports, and undoing a batch on Windows.
tags:
  - windows
  - image-processing
  - batch-resize
  - mcp
  - dotnet
  - skia
---

> **Distribution (Agensi policy):** This skill ships **source only** — no precompiled
> `.exe` or `.dll` is included in the ZIP. The server is built locally with the .NET 10
> SDK, so it can be audited and stays below the binary/size limits. Build once, then
> point your MCP client at the compiled `ImageDelivery.exe`.

## Build the server (required, Windows x64)

Requires the **.NET 10 SDK**. From the repository root run:

```bash
dotnet publish src/ImageDelivery/ImageDelivery.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o ./dist
```

The output `./dist` contains `ImageDelivery.exe` plus the native `libSkiaSharp.dll`
(both must stay together — keep the whole folder). Copy `./dist` to your chosen install
directory, e.g. `C:\Tools\ImageDelivery\`. Below, `<INSTALL_DIR>` means that directory.

## Connect the server

See `examples/mcp-config.json` for the connection shape; replace the sample paths with
your `<INSTALL_DIR>`:

```json
{"mcpServers":{"image-delivery":{"command":"<INSTALL_DIR>\\ImageDelivery.exe","args":["--state-dir","<INSTALL_DIR>\\state"]}}}
```

Use the connected ImageDelivery MCP server's four tools. This skill does not install or
start a server itself.

1. Use `list_images` on the user's source directory. Follow `next_offset` to inspect additional pages. Read per-file `errors`; an extension match does not guarantee a valid image.
2. Select or create a JSON preset using `schemas/preset.schema.json` and `presets/`. Always provide `sku_map_path`, an absolute path to JSON with `schema_version: 1` and `items` entries containing `source` (source-relative path) and `sku`. Example: `{"schema_version":1,"items":[{"source":"photo1.jpg","sku":"A001"}]}`. Original naming still requires the parameter but accepts `items: []`. Do not infer missing SKUs from content.
3. Call `process_images` with `dry_run: true`. Use an absent or empty output directory outside the source directory; non-empty directories are rejected. Resolve name collisions, missing mappings and invalid input before execution. A dry run cannot predict compressed byte size.
4. Execute the authorized batch with `dry_run: false`. Retain the full `operation_id`, `state_directory` and `manifest_path`. Check each item: `noncompliant` outputs exist but do not meet the specification; `partial` is not full success.
5. Call `verify_output` with that operation ID. Report pass/fail counts and the CSV path. Verification uses the stored preset snapshot, expected filenames, decodable pixels and SHA-256 hashes. A retry needs a new `report_path` if a report already exists.
6. When the user requests undo, call `undo_last` with the expected operation ID. Only the most recent active batch can be undone. Modified files block preflight; never work around this by manually deleting them. Unrelated files are preserved. If undo is partial, resolve the reported file lock or IO problem and retry the same operation.

All paths supplied as directories, presets, maps or reports must be absolute local paths. `files` and SKU-map `source` values are relative to `source_directory`. Reparse points and network paths are unsupported. Unknown JSON fields are rejected.

Operation IDs returned by processing are lowercase GUID N strings: exactly 32 hexadecimal characters (`^[0-9a-f]{32}$`). Pass the complete value unchanged to verification or undo; never use a shortened display ID, ellipsis, manifest path or `.json` filename. Uppercase, standard hyphenated/braced GUIDs and surrounding whitespace are accepted and normalized. A dry run returns null, not an executable operation ID. IDs are scoped to `--state-dir`: keep that directory unchanged across calls. `NOT_FOUND` gives the expected manifest path; `INVALID_OPERATION_ID` means the supplied format is invalid.

Failed batches remain verifiable. An interrupted `running` manifest, or complete orphan `.json.tmp`, is diagnosed as `failed` with `INTERRUPTED` on the next access; normal write-capable calls persist recovery while dry runs do not. If no output directory exists, verification writes its default CSV inside the state directory. Corrupt JSON produces `CORRUPT_MANIFEST` with its path, never a fabricated successful recovery. Inspect `operation_status`, `issues` and file-level results before retrying. Undo preserves an output directory that already existed before processing.

`fit` preserves aspect ratio within the bounds; `pad` adds the specified RGB background; `crop` crops the center. No intelligent crop or alpha-preserving output is promised: output is composited onto the preset's RGB background. EXIF orientation is applied, then original metadata is discarded. PNG is lossless; its quality fields do not control compression. A byte limit that cannot be reached within quality constraints is a failed specification, not permission to shrink dimensions further.

The server's startup `--dry-run` switch forces all tools to avoid writes regardless of their arguments. Runtime state defaults to `%LOCALAPPDATA%\ImageDelivery`; use `--state-dir` to place it elsewhere. A relative `--state-dir` resolves against the EXE directory, not the shell's current working directory. The server uses a named mutex, not `writer.lock`; `BUSY` means another process owns the state, while `STATE_DIRECTORY_UNWRITABLE` identifies an actual state-write failure. After building, keep the whole published folder together: the native `libSkiaSharp.dll` must remain beside `ImageDelivery.exe`. No startup native extraction is needed. Optional `start.cmd` (in `packaging/`) forwards arguments and sets `DOTNET_BUNDLE_EXTRACT_BASE_DIR` to the adjacent `.extract` path without creating it; direct EXE registration also works.
