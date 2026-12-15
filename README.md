# ImageDelivery 0.1.2

Windows x64 local MCP server for batch image delivery. Four tools, stdio only, no GUI, no tray, no cloud calls. The self-contained folder distribution requires no separately installed .NET runtime. Managed assemblies are bundled in the EXE; native libraries ship beside it and do not need startup extraction.

## Run

Extract the entire `dist/ImageDelivery-win-x64.zip`. Register the extracted `ImageDelivery.exe` in a compatible MCP client using `examples/mcp-config.json`, replacing its paths. Keep all adjacent DLLs and support files: do not copy just the EXE. The skill supplies workflow guidance; the MCP client must still register the executable.

`start.cmd` is an optional launcher. It forwards arguments and exit status, preserves the current working directory, and sets `DOTNET_BUNDLE_EXTRACT_BASE_DIR` to `.extract` beside the EXE. This release does not require or create that extraction directory. The launcher does not change filesystem permissions. Direct EXE registration remains recommended for MCP clients.

```powershell
.\ImageDelivery.exe --state-dir 'D:\ImageDeliveryState'
.\ImageDelivery.exe --state-dir 'D:\ImageDeliveryState' --dry-run
.\ImageDelivery.exe --state-dir '.state'
```

The process waits for newline-delimited UTF-8 JSON-RPC messages on stdin. stdout contains protocol messages only. Close stdin to exit. `--help` writes usage to stderr. Supported MCP negotiation versions: 2024-11-05, 2025-03-26 and 2025-06-18; tools/call also provides structuredContent.

`--state-dir` accepts an absolute or relative path. Relative paths resolve against the directory containing `ImageDelivery.exe`, **not** the shell's current directory. For example, with the EXE in `D:\Tools\ImageDelivery`, `--state-dir .state` means `D:\Tools\ImageDelivery\.state`. Processing and verification responses include `state_directory` and `manifest_path`.

## Tools

| Tool | Required input | Main result |
| --- | --- | --- |
| list_images | directory | image dimensions/format/bytes, errors, pagination |
| process_images | source_directory, output_directory, preset_path, sku_map_path | operation_id, per-file results, manifest_path, state_directory |
| verify_output | operation_id | pass/fail results, UTF-8 BOM CSV report |
| undo_last | expected_operation_id | planned/undone/blocked/partial, per-file actions |

`schemas/tools.schema.json` contains the tool declarations returned by tools/list. Input schemas reject unknown fields. Optional `dry_run` on the three write-capable tools suppresses writes. Startup `--dry-run` overrides false tool arguments. `list_images` supports `recursive`, `formats`, `offset`, `limit`. `process_images` supports relative `files` and `recursive` when scanning.

`sku_map_path` is required in both schema and runtime, including presets using original naming. It points to an absolute JSON file path:

```json
{"schema_version":1,"items":[{"source":"photo1.jpg","sku":"A001"},{"source":"photo2.jpg","sku":"A002"}]}
```

`source` is relative to `source_directory`; SKU naming requires a mapping for every selected file. For original naming, use `{"schema_version":1,"items":[]}`. The included square preset produces names such as `A001_01.jpg`, not `A001.jpg`.

## Operation IDs and failed runs

Version 0.1.2 centralizes ID generation through GUID N formatting, checks the exact 32-character lowercase-hex invariant before saving a manifest and returning a processing result, and tests 1,000 generated IDs against both that invariant and the verifier. Tests also cover deterministic leading zeros and matching IDs across MCP text, structuredContent, manifest content and filenames. The initialize response identifies version 0.1.2. The ZIP contains release.json with the EXE SHA-256; the ZIP SHA-256 is written alongside the ZIP.

- `process_images` returns a complete lowercase GUID in **N format: exactly 32 hexadecimal characters**, matching `^[0-9a-f]{32}$`, for example `1234567890abcdef1234567890abcdef`. `dry_run` returns null and creates no operation.
- Pass that exact `operation_id` to `verify_output` and `expected_operation_id` to `undo_last`. The parser also accepts uppercase hex, standard hyphenated GUIDs, braces around hyphenated GUIDs, and leading/trailing whitespace; all normalize to lowercase N format. Prefixes, ellipses, file paths and `.json` suffixes are invalid (`INVALID_OPERATION_ID`).
- IDs are local to the selected state directory. Use the same `--state-dir` for process, verify and undo. `NOT_FOUND` identifies the resolved state directory and expected manifest path; it does not imply a malformed ID. A manifest filename is `<operation_id>.json`.
- Once execution starts and its initial manifest is saved, failures return a queryable batch with `failed` status (or `partial` for mixed file outcomes). Preflight argument/name errors do not create a batch. State storage failures produce `STATE_DIRECTORY_UNWRITABLE` with the resolved directory; no program can persist a failure when storage itself is unwritable.
- A killed process cannot finalize its manifest immediately. On the next non-dry write-capable call in the same state directory, inactive `running` manifests are marked `failed` with `INTERRUPTED`. Complete orphan `<id>.json.tmp` records are recovered into `<id>.json` and marked failed. Dry-run verification can diagnose such a record without persisting changes.
- `verify_output` accepts failed/recovered operation IDs. Its response includes `operation_status`, `issues`, individual missing/changed files and normal pass/fail counts. If the output directory was never created, the default CSV is saved to `<state_directory>\<id>.verification.csv`.
- Malformed/truncated JSON cannot be reconstructed reliably; direct lookup reports `CORRUPT_MANIFEST` and its exact path, preserving the original bytes rather than claiming “not found.”

## Presets and guarantees

- JPEG, PNG, static WebP; images must be sRGB (or without a specified color space), at most 40 megapixels. Up to 10,000 input files per batch.
- EXIF orientation is normalized. Original metadata is not copied. Rendering composites against the preset RGB background; original transparency is not retained in output.
- `fit` preserves aspect ratio within requested bounds. `pad` produces exact canvas size. `crop` uses the center and fails if filling the canvas requires forbidden upscaling.
- JPEG/WebP quality is tried from `quality` down to `min_quality`, stopping at the first result within `max_bytes`. PNG remains lossless. Unreachable limits produce `noncompliant` files, explicitly recorded and rejected by verification. Quality numbers are encoder settings, not a perceptual quality guarantee.
- Presets require all fields shown in examples, including `max_bytes` (null disables the cap). The runtime also checks cross-field rules: `min_quality <= quality`, and canvas pixels <= 40 million.
- SKU mapping is explicit. Names are `SKU_sequence.ext`, assigned in stable source-path order per SKU. Windows-invalid/reserved names, duplicate inputs, missing mappings and output collisions fail preflight. `original` naming retains the stem and flattens files into the new output directory; duplicate stems therefore fail.
- Original images are never modified. Outputs are never overwritten. The output directory may be absent or already exist **and be empty**, including no hidden files or child directories. Non-empty directories are rejected. Source, output and state directories must be separate; do not use symlinks, junctions or UNC paths.
- Each batch records a preset snapshot, expected dimensions and output hashes under `--state-dir`. Keep this state to verify or undo. State JSON is trusted local bookkeeping, not an authorization boundary against another process running as the same user.
- A Windows named mutex serializes accesses across server processes using the same state path in the same Windows session. No `writer.lock` file is opened or created; stale/inaccessible lock files do not block the new version. Genuine concurrent access reports `BUSY` rather than continuing unsynchronized. Stop older ImageDelivery versions before switching; they use a different locking mechanism. Do not use the same state directory concurrently from different Windows sessions.
- Interrupted writes are recorded before creation. A partially written output whose hash differs blocks undo; inspect it rather than force deletion. Recovery repairs interrupted bookkeeping, not partially encoded images; there is no transaction guarantee across all files.
- Verification checks missing, changed, undecodable and unexpected files. Unexpected directories count as unexpected entries. CSV records expected files and unexpected entries, escapes fields, and neutralizes formula-leading text.
- Undo removes only recorded unchanged images/reports. Missing files are already absent. Modified outputs block preflight; execution-time errors yield partial. Extra user files remain. An empty output directory is removed nonrecursively only if the batch created it; pre-existing empty directories remain. State audit records remain.

## Build and test

Requires .NET 10 SDK on Windows x64. Run from the repository root:

```powershell
.\packaging\publish.ps1
```

The script places CLI home, NuGet cache, TEMP/TMP and bundle extraction beneath `.local`, disables first-run HTTPS certificate generation, builds the solution, runs the real stdio integration harness, publishes with `IncludeNativeLibrariesForSelfExtract=false` and `IncludeAllContentForSelfExtract=false`, and packages the whole output directory. It tests the extracted EXE and `start.cmd` using a real cmd echo pipeline, then runs image-processing integration tests with an impossible extraction path. Test artifacts are under `tests/artifacts`; each successful integration run includes a full MCP transcript and a CSV retained as evidence after undo.

For manual builds, set the same environment variables shown in that script before invoking `dotnet build ImageDelivery.sln -c Release`. The test harness is a dependency-light executable, run with `dotnet run --project tests/ImageDelivery.Tests -c Release --no-build -- ABSOLUTE_REPO_PATH [ABSOLUTE_EXE_PATH]`.

Earlier builds embedded native libraries and required the .NET host to extract them before Program ran. That could fail with access-denied errors even before MCP initialization. This release ships native libraries adjacent to the EXE and does not rely on `%TEMP%\.net` or any other extraction directory. State still defaults to `%LOCALAPPDATA%\ImageDelivery` unless `--state-dir` is supplied; processing requires a writable state and output directory.

## Release scope

ZIP is prepared locally; it has not been uploaded to or validated by Agensi. There is no code-signing certificate, installer, online licensing or payment integration. First release targets Windows x64 only. Commercial sale terms and listing metadata remain the publisher's responsibility. Bundled third-party notices are included in `licenses/`.
