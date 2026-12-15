using System.Text;
using System.Text.Json;

namespace ImageDelivery;

public sealed class DeliveryService(string stateDirectory, bool forceDryRun)
{
    private readonly OperationStore store = new(stateDirectory);
    private static Issue Error(Exception ex) => new(ex is ToolException t ? t.Code : "IO_ERROR", ex.Message);
    private static string DirectoryInput(string value)
    {
        var path = Paths.Absolute(value);
        if (!Directory.Exists(path)) throw new ToolException("NOT_FOUND", $"Directory not found: {path}");
        return path;
    }
    private static void CheckOutputDirectory(string output)
    {
        Paths.Absolute(output);
        if (File.Exists(output) || Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
            throw new ToolException("OUTPUT_EXISTS", "output_directory must be absent or empty; refusing to use a file or non-empty directory.");
    }
    private static List<string> Scan(string root, bool recursive, string[] formats) => Directory.EnumerateFiles(root, "*", new EnumerationOptions
    {
        RecurseSubdirectories = recursive, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false
    }).Where(p => formats.Contains(Images.ExtensionFormat(p))).OrderBy(p => Path.GetRelativePath(root, p), StringComparer.OrdinalIgnoreCase).ToList();
    public object Call(string name, JsonElement input) => name switch
    {
        "list_images" => List(input), "process_images" => Process(input), "verify_output" => Verify(input), "undo_last" => Undo(input),
        _ => throw new ToolException("UNKNOWN_TOOL", $"Unknown tool: {name}")
    };
    private object List(JsonElement input)
    {
        var a = new Arguments(input, "directory", "recursive", "formats", "offset", "limit"); a.Validate();
        var root = DirectoryInput(a.String("directory"));
        var formats = a.Strings("formats", Images.Formats);
        if (formats.Length == 0 || formats.Any(f => !Images.Formats.Contains(f))) throw new ToolException("INVALID_ARGUMENT", "Invalid formats.");
        var offset = a.Int("offset", 0, 0, int.MaxValue);
        var limit = a.Int("limit", 100, 1, 1000);
        var files = Scan(root, a.Bool("recursive"), formats);
        List<ImageInfo> images = []; List<FileError> errors = [];
        foreach (var file in files.Skip(offset).Take(limit))
            try { images.Add(Images.Info(file, root)); } catch (Exception ex) { errors.Add(new(file, [Error(ex)])); }
        return new { directory = root, total_candidates = files.Count, images, errors, next_offset = (long)offset + limit < files.Count ? (int?)(offset + limit) : null };
    }
    private object Process(JsonElement input)
    {
        var a = new Arguments(input, "source_directory", "output_directory", "preset_path", "files", "recursive", "sku_map_path", "dry_run"); a.Validate();
        var dry = a.Bool("dry_run") || forceDryRun;
        var root = DirectoryInput(a.String("source_directory"));
        var output = Paths.Absolute(a.String("output_directory"));
        if (Paths.Within(root, output) || Paths.Within(output, root) || Paths.Within(output, store.DirectoryPath) || Paths.Within(store.DirectoryPath, output)) throw new ToolException("INVALID_PATH", "Source, output and state directories must be separate.");
        CheckOutputDirectory(output);
        var presetPath = Paths.Absolute(a.String("preset_path"));
        var preset = Images.LoadPreset(presetPath);
        var files = a.Has("files") ? a.Strings("files", []).Select(p => Paths.RelativeFile(root, p)).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList() : Scan(root, a.Bool("recursive"), preset.InputFormats);
        if (files.Count == 0 || files.Count > 10000) throw new ToolException("INVALID_ARGUMENT", "Select between 1 and 10000 images.");
        if (files.Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count) throw new ToolException("DUPLICATE_SOURCE", "Duplicate input files.");
        Dictionary<string, string> skus = new(StringComparer.OrdinalIgnoreCase);
        // Required by the tool schema for every preset; original naming accepts items: [].
        {
            var map = Json.Read<SkuMap>(Paths.Absolute(a.String("sku_map_path")));
            if (map.SchemaVersion != 1 || map.Items is null) throw new ToolException("INVALID_SKU_MAP", "Invalid SKU map.");
            foreach (var entry in map.Items)
            {
                if (entry is null || string.IsNullOrWhiteSpace(entry.Source) || string.IsNullOrWhiteSpace(entry.Sku)) throw new ToolException("INVALID_SKU_MAP", "Source and SKU are required.");
                Paths.Name(entry.Sku);
                if (!skus.TryAdd(Paths.RelativeFile(root, entry.Source), entry.Sku)) throw new ToolException("DUPLICATE_SOURCE", "Duplicate SKU mapping source.");
            }
        }
        var op = new Operation { Id = OperationIds.NewId(), Created = DateTimeOffset.UtcNow, SourceDirectory = root, OutputDirectory = output, Preset = preset, PresetSha256 = Paths.Hash(presetPath) };
        HashSet<string> destinations = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> counts = new(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            Paths.Absolute(file);
            if (!File.Exists(file)) throw new ToolException("NOT_FOUND", $"Source file missing: {file}");
            if (!preset.InputFormats.Contains(Images.ExtensionFormat(file))) throw new ToolException("UNSUPPORTED_FORMAT", $"Input extension not allowed: {file}");
            string? sku = null;
            var stem = Path.GetFileNameWithoutExtension(file);
            if (preset.Naming.Mode == "sku")
            {
                if (!skus.TryGetValue(file, out sku)) throw new ToolException("SKU_MISSING", $"SKU mapping missing: {file}");
                var number = counts.GetValueOrDefault(sku, preset.Naming.SequenceStart);
                counts[sku] = checked(number + 1);
                stem = sku + "_" + number.ToString("D" + preset.Naming.SequenceDigits);
            }
            Paths.Name(stem);
            var dest = Path.Combine(output, stem + (preset.Encoding.Format == "jpeg" ? ".jpg" : "." + preset.Encoding.Format));
            if (!destinations.Add(dest)) throw new ToolException("NAME_COLLISION", $"Duplicate output name: {dest}");
            var item = new Item { SourcePath = file, OutputPath = dest, Sku = sku };
            try
            {
                var info = Images.Info(file, root);
                if (!preset.InputFormats.Contains(info.Format)) throw new ToolException("UNSUPPORTED_FORMAT", "Actual image format is not allowed by preset.");
                using var decoded = Images.Decode(file);
                (item.ExpectedWidth, item.ExpectedHeight) = Images.Dimensions(info.Width, info.Height, preset.Resize);
                if (preset.Resize.Mode == "crop" && !preset.Resize.AllowUpscale && (info.Width < preset.Resize.Width || info.Height < preset.Resize.Height)) throw new ToolException("UPSCALE_REQUIRED", "Crop requires upscaling.");
            }
            catch (Exception ex) { item.Status = "failed"; item.Issues.Add(Error(ex)); }
            op.Items.Add(item);
        }
        if (dry) return ProcessResult(op, true);
        using var guard = store.Lock();
        Paths.Absolute(output);
        CheckOutputDirectory(output);
        op.OutputDirectoryCreated = !Directory.Exists(output);
        store.Save(op);
        try
        {
        Directory.CreateDirectory(output);
        foreach (var item in op.Items.Where(i => i.Status == "planned"))
        {
            try
            {
                var bytes = Images.Process(item.SourcePath, preset);
                // Persist ownership before writing, enabling recovery after an interrupted write.
                item.Sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
                store.Save(op);
                Paths.NewFile(item.OutputPath!, bytes);
                item.Image = Images.Info(item.OutputPath!, output);
                item.Issues.AddRange(Check(item, item.Image, preset));
                item.Status = item.Issues.Count == 0 ? "succeeded" : "noncompliant";
            }
            catch (Exception ex) { item.Status = "failed"; item.Issues.Add(Error(ex)); }
            store.Save(op);
        }
        op.Status = op.Items.All(i => i.Status == "succeeded") ? "completed" : op.Items.All(i => i.Status == "failed") ? "failed" : "partial";
        }
        catch (Exception ex)
        {
            op.Status = "failed";
            op.Issues.Add(Error(ex));
            foreach (var item in op.Items.Where(i => i.Status == "planned"))
            {
                item.Status = "failed";
                item.Issues.Add(new("BATCH_FAILED", ex.Message));
            }
        }
        store.Save(op);
        return ProcessResult(op, false);
    }
    private object ProcessResult(Operation op, bool dry) => new
    {
        status = dry ? "planned" : op.Status, operation_id = dry ? null : OperationIds.RequireCanonical(op.Id), op.OutputDirectory, op.PresetSha256,
        summary = new { planned = op.Items.Count, succeeded = op.Items.Count(i => i.Status == "succeeded"), failed = op.Items.Count(i => i.Status == "failed"), noncompliant = op.Items.Count(i => i.Status == "noncompliant") },
        items = op.Items, manifest_path = dry ? null : store.Manifest(op.Id), state_directory = store.DirectoryPath, issues = op.Issues
    };
    private static List<Issue> Check(Item item, ImageInfo actual, Preset preset)
    {
        List<Issue> issues = [];
        if (actual.Format != preset.Encoding.Format) issues.Add(new("FORMAT_MISMATCH", "Output format differs from preset."));
        if (actual.Width != item.ExpectedWidth || actual.Height != item.ExpectedHeight) issues.Add(new("SIZE_MISMATCH", "Output dimensions differ from planned dimensions."));
        if (preset.Encoding.MaxBytes is { } max && actual.Bytes > max) issues.Add(new("BYTE_LIMIT_EXCEEDED", $"{actual.Bytes} bytes exceeds {max}."));
        return issues;
    }
    private object Verify(JsonElement input)
    {
        var a = new Arguments(input, "operation_id", "report_path", "dry_run"); a.Validate();
        var dry = a.Bool("dry_run") || forceDryRun;
        using var guard = store.Lock(!dry);
        var op = store.Get(a.String("operation_id"), !dry);
        if (op.Undone) throw new ToolException("OPERATION_UNDONE", "Operation has been undone.");
        var defaultReport = Directory.Exists(op.OutputDirectory) ? Path.Combine(op.OutputDirectory, "verification.csv") : Path.Combine(store.DirectoryPath, op.Id + ".verification.csv");
        var report = Paths.Absolute(a.String("report_path", defaultReport));
        if (File.Exists(report) || Directory.Exists(report)) throw new ToolException("REPORT_EXISTS", "Report path must not exist.");
        if (!dry && !Directory.Exists(Path.GetDirectoryName(report))) throw new ToolException("NOT_FOUND", "Report parent directory must exist.");
        List<object> results = [];
        var csv = new StringBuilder("source_path,output_path,sku,format,width,height,bytes,passed,error_codes,message\r\n");
        int passed = 0, missing = 0;
        foreach (var item in op.Items)
        {
            List<Issue> issues = item.Status == "failed" ? [.. item.Issues] : []; ImageInfo? actual = null;
            if (!File.Exists(item.OutputPath)) { missing++; issues.Add(new("MISSING", "Expected output is missing.")); }
            else try
            {
                actual = Images.Info(item.OutputPath!, op.OutputDirectory);
                using var decoded = Images.Decode(item.OutputPath!);
                issues.AddRange(Check(item, actual, op.Preset));
                if (item.Sha256 is null || Paths.Hash(item.OutputPath!) != item.Sha256) issues.Add(new("HASH_MISMATCH", "Output has changed or was not completed."));
            }
            catch (Exception ex) { issues.Add(Error(ex)); }
            if (issues.Count == 0) passed++;
            results.Add(new { item.SourcePath, item.OutputPath, passed = issues.Count == 0, actual, issues });
            csv.AppendLine(string.Join(',', new[] { item.SourcePath, item.OutputPath ?? "", item.Sku ?? "", actual?.Format ?? "", actual?.Width.ToString() ?? "", actual?.Height.ToString() ?? "", actual?.Bytes.ToString() ?? "", issues.Count == 0 ? "true" : "false", string.Join(';', issues.Select(i => i.Code)), string.Join("; ", issues.Select(i => i.Message)) }.Select(Csv)));
        }
        var expected = op.Items.Select(i => i.OutputPath!).Concat(op.Reports.Select(r => r.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unexpected = Directory.Exists(op.OutputDirectory) ? Directory.EnumerateFileSystemEntries(Paths.Absolute(op.OutputDirectory), "*", new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = 0 }).Where(p => !expected.Contains(p)).ToList() : [];
        foreach (var file in unexpected)
        {
            var issues = new[] { new Issue("UNEXPECTED_FILE", "File or directory is not recorded in the batch.") };
            results.Add(new { source_path = "", output_path = file, passed = false, actual = (ImageInfo?)null, issues });
            csv.AppendLine(string.Join(',', new[] { "", file, "", "", "", "", "", "false", "UNEXPECTED_FILE", issues[0].Message }.Select(Csv)));
        }
        if (!dry)
        {
            var bytes = new UTF8Encoding(true).GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
            op.Reports.Add(new(report, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes))));
            store.Save(op);
            Paths.NewFile(report, bytes);
        }
        return new { operation_id = op.Id, operation_status = op.Status, state_directory = store.DirectoryPath, manifest_path = store.Manifest(op.Id), issues = op.Issues, status = op.Status != "failed" && passed == op.Items.Count && unexpected.Count == 0 ? "passed" : "failed", summary = new { expected = op.Items.Count, passed, failed = op.Items.Count - passed, missing, unexpected = unexpected.Count }, report_path = dry ? null : report, results };
    }
    private static string Csv(string value)
    {
        if (value.Length > 0 && "=+-@\t\r\n".Contains(value.TrimStart().FirstOrDefault())) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
    private object Undo(JsonElement input)
    {
        var a = new Arguments(input, "expected_operation_id", "dry_run"); a.Validate();
        var dry = a.Bool("dry_run") || forceDryRun;
        using var guard = store.Lock(!dry);
        var op = store.Last();
        if (op.Id != OperationStore.NormalizeId(a.String("expected_operation_id"))) throw new ToolException("OPERATION_MISMATCH", "expected_operation_id is not the latest active operation.");
        List<object> files = []; List<Issue> issues = [];
        var owned = op.Items.Where(i => i.Sha256 != null).Select(i => new OwnedFile(i.OutputPath!, i.Sha256!)).Concat(op.Reports).Where(f => !op.Deleted.Contains(f.Path)).ToList();
        foreach (var file in owned)
        {
            try
            {
                Paths.Absolute(file.Path);
                if (Directory.Exists(file.Path) || File.Exists(file.Path) && Paths.Hash(file.Path) != file.Sha256)
                    throw new ToolException("MODIFIED_FILE", $"Refusing to remove changed file: {file.Path}");
            }
            catch (Exception ex) { var issue = Error(ex); issues.Add(issue); files.Add(new { path = file.Path, action = "blocked", issues = new[] { issue } }); }
        }
        if (issues.Count > 0) return new { operation_id = op.Id, status = "blocked", files, issues };
        foreach (var file in owned)
        {
            if (dry) { files.Add(new { path = file.Path, action = "would_delete", issues = Array.Empty<Issue>() }); continue; }
            try
            {
                Paths.Absolute(file.Path);
                if (File.Exists(file.Path))
                {
                    // Hold an exclusive handle across hash verification and deletion to prevent concurrent edits.
                    using var handle = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Delete);
                    var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(handle));
                    if (hash != file.Sha256) throw new ToolException("MODIFIED_FILE", "File changed during undo.");
                    File.Delete(file.Path);
                }
                op.Deleted.Add(file.Path); store.Save(op);
                files.Add(new { path = file.Path, action = "deleted", issues = Array.Empty<Issue>() });
            }
            catch (Exception ex) { var issue = Error(ex); issues.Add(issue); files.Add(new { path = file.Path, action = "failed", issues = new[] { issue } }); break; }
        }
        if (!dry && issues.Count == 0)
        {
            try
            {
                Paths.Absolute(op.OutputDirectory);
                if (op.OutputDirectoryCreated && Directory.Exists(op.OutputDirectory) && !Directory.EnumerateFileSystemEntries(op.OutputDirectory).Any()) Directory.Delete(op.OutputDirectory, false);
                op.Undone = true; store.Save(op);
            }
            catch (Exception ex) { issues.Add(Error(ex)); }
        }
        return new { operation_id = op.Id, status = dry ? "planned" : issues.Count == 0 ? "undone" : "partial", files, issues };
    }
}
