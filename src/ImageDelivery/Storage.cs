using System.Security.Cryptography;
using System.Text;

namespace ImageDelivery;

public static class Paths
{
    public static string Absolute(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith("\\\\")) throw new ToolException("INVALID_PATH", "Use a fully-qualified local path (UNC paths are unsupported).");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        for (var current = full; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            if ((Directory.Exists(current) || File.Exists(current)) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new ToolException("UNSAFE_PATH", $"Reparse points are unsupported: {current}");
        return full;
    }
    public static bool Within(string root, string path) => path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    public static string RelativeFile(string root, string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Contains(':')) throw new ToolException("INVALID_PATH", "File paths must be relative to source_directory.");
        var full = Absolute(Path.Combine(root, relative));
        if (!Within(root, full) || full == root) throw new ToolException("INVALID_PATH", "File path escapes source_directory.");
        return full;
    }
    public static void Name(string value)
    {
        var stem = value.Split('.')[0].ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(value) || value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || value.EndsWith('.') || value.EndsWith(' ') || value.Length > 160 ||
            stem is "CON" or "PRN" or "AUX" or "NUL" || System.Text.RegularExpressions.Regex.IsMatch(stem, "^(COM|LPT)[1-9¹²³]$"))
            throw new ToolException("INVALID_NAME", $"Invalid Windows name: {value}");
    }
    public static string Hash(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
    public static void NewFile(string file, byte[] data)
    {
        Absolute(file);
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(data);
        stream.Flush(true);
    }
}

public sealed class OperationStore(string directory)
{
    public string DirectoryPath { get; } = Paths.Absolute(Path.GetFullPath(directory, AppContext.BaseDirectory));
    public string Manifest(string id) => Path.Combine(DirectoryPath, id + ".json");
    public static string NormalizeId(string id)
    {
        var value = id.Trim();
        if (Guid.TryParseExact(value, "N", out var guid) || Guid.TryParseExact(value, "D", out guid) || Guid.TryParseExact(value, "B", out guid)) return guid.ToString("N");
        throw new ToolException("INVALID_OPERATION_ID", "operation_id must be the complete 32 hexadecimal characters returned by process_images (no ellipsis, filename or path). Hyphenated GUIDs, braces and surrounding whitespace are also accepted.");
    }
    public IDisposable Lock(bool writable = true)
    {
        Paths.Absolute(DirectoryPath);
        // Synchronize processes without requiring access to an existing writer.lock file.
        var key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(DirectoryPath.ToUpperInvariant())));
        var mutex = new Mutex(false, @"Local\ImageDelivery-" + key);
        bool acquired;
        try { acquired = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { acquired = true; }
        catch { mutex.Dispose(); throw; }
        if (!acquired) { mutex.Dispose(); throw new ToolException("BUSY", $"Another ImageDelivery process is using state directory '{DirectoryPath}'. Retry after it finishes."); }
        var lease = new MutexLease(mutex);
        try
        {
            if (writable)
            {
                try { Directory.CreateDirectory(DirectoryPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw StateError(ex); }
                // A mutex held by us proves that earlier running manifests have no active writer.
                foreach (var id in Ids())
                    try { _ = Get(id, true); }
                    catch (ToolException ex) when (ex.Code == "CORRUPT_MANIFEST") { /* Preserve corrupt records; direct lookup reports their exact path. */ }
            }
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }
    private sealed class MutexLease(Mutex mutex) : IDisposable
    {
        public void Dispose() { mutex.ReleaseMutex(); mutex.Dispose(); }
    }
    private ToolException StateError(Exception ex) => new("STATE_DIRECTORY_UNWRITABLE", $"Cannot write state directory '{DirectoryPath}': {ex.Message}");
    public void Save(Operation operation)
    {
        OperationIds.RequireCanonical(operation.Id);
        var target = Manifest(operation.Id);
        var temp = target + ".tmp";
        Paths.Absolute(target);
        Paths.Absolute(temp);
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(Json.Serialize(operation));
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(temp, target, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw StateError(ex); }
    }
    public Operation Get(string id, bool persistRecovery = false)
    {
        id = NormalizeId(id);
        var path = Paths.Absolute(Manifest(id));
        var temporary = Paths.Absolute(path + ".tmp");
        var orphan = !File.Exists(path) && File.Exists(temporary);
        if (!File.Exists(path) && !orphan) throw new ToolException("NOT_FOUND", $"Operation '{id}' was not found in state directory '{DirectoryPath}'. Expected manifest: '{path}'. Use the same --state-dir as process_images; IDs are not global.");
        Operation op;
        try
        {
            op = Json.Read<Operation>(orphan ? temporary : path);
            if (NormalizeId(op.Id) != id || op.Preset is null || string.IsNullOrWhiteSpace(op.OutputDirectory) || op.Items is null) throw new InvalidDataException("Incomplete or mismatched manifest.");
            op.Id = id;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ToolException or InvalidDataException)
        { throw new ToolException("CORRUPT_MANIFEST", $"Cannot read manifest '{(orphan ? temporary : path)}': {ex.Message}. Original file retained."); }
        if (op.Status == "running" || orphan)
        {
            op.Status = "failed";
            op.Issues.Add(new("INTERRUPTED", "The previous run ended before committing its final status. Inspect output verification results before retrying."));
            foreach (var item in op.Items.Where(i => i.Status == "planned"))
            {
                item.Status = "failed";
                item.Issues.Add(new("INTERRUPTED", "File processing did not commit a final result."));
            }
            if (persistRecovery) Save(op);
        }
        return op;
    }
    private IEnumerable<string> Ids() => Directory.Exists(DirectoryPath) ? Directory.EnumerateFiles(DirectoryPath, "*.json*")
        .Where(p => p.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".json.tmp", StringComparison.OrdinalIgnoreCase))
        .Select(p => Path.GetFileName(p).Split('.')[0]).Where(s => Guid.TryParseExact(s, "N", out _)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : [];
    public Operation Last()
    {
        if (!Directory.Exists(DirectoryPath)) throw new ToolException("NOT_FOUND", "No operation to undo.");
        return Ids().Select(id => Get(id))
            .Where(o => !o.Undone).OrderByDescending(o => o.Created).FirstOrDefault() ?? throw new ToolException("NOT_FOUND", "No operation to undo.");
    }
}
