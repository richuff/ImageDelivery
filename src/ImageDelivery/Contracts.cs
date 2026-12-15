using System.Text.Json;
using System.Text.Json.Serialization;

namespace ImageDelivery;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    public static string Serialize(object? value) => JsonSerializer.Serialize(value, Options);
    public static T Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options)
        ?? throw new ToolException("INVALID_JSON", "JSON must not be null.");
}

public sealed class ToolException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
public record Issue(string Code, string Message);
public record ImageInfo(string Path, string RelativePath, string Format, int Width, int Height, long Bytes, bool HasAlpha);
public record FileError(string Path, List<Issue> Issues);
public sealed record Preset(int SchemaVersion, string Id, string[] InputFormats, Resize Resize, Encoding Encoding, Naming Naming);
public sealed record Resize(int Width, int Height, string Mode, bool AllowUpscale, string Background);
public sealed record Encoding(string Format, int Quality, int MinQuality, long? MaxBytes);
public sealed record Naming(string Mode, int SequenceStart, int SequenceDigits);
public sealed record SkuMap(int SchemaVersion, SkuEntry[] Items);
public sealed record SkuEntry(string Source, string Sku);
public sealed class Item
{
    public string SourcePath { get; set; } = "";
    public string? OutputPath { get; set; }
    public string? Sku { get; set; }
    public string Status { get; set; } = "planned";
    public ImageInfo? Image { get; set; }
    public string? Sha256 { get; set; }
    public int ExpectedWidth { get; set; }
    public int ExpectedHeight { get; set; }
    public List<Issue> Issues { get; set; } = [];
}
public sealed class Operation
{
    public string Id { get; set; } = "";
    public DateTimeOffset Created { get; set; }
    public string SourceDirectory { get; set; } = "";
    public string OutputDirectory { get; set; } = "";
    public bool OutputDirectoryCreated { get; set; } = true;
    public string PresetSha256 { get; set; } = "";
    public Preset Preset { get; set; } = null!;
    public string Status { get; set; } = "running";
    public List<Item> Items { get; set; } = [];
    public List<OwnedFile> Reports { get; set; } = [];
    public HashSet<string> Deleted { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Undone { get; set; }
    public List<Issue> Issues { get; set; } = [];
}
public record OwnedFile(string Path, string Sha256);

public sealed class Arguments(JsonElement value, params string[] allowed)
{
    public void Validate()
    {
        if (value.ValueKind != JsonValueKind.Object) throw new ToolException("INVALID_ARGUMENT", "arguments must be an object.");
        foreach (var p in value.EnumerateObject())
            if (!allowed.Contains(p.Name)) throw new ToolException("INVALID_ARGUMENT", $"Unknown field: {p.Name}");
    }
    public string String(string name, string? fallback = null)
    {
        if (!value.TryGetProperty(name, out var v)) return fallback ?? throw new ToolException("INVALID_ARGUMENT", $"Missing {name}.");
        if (v.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(v.GetString())) throw new ToolException("INVALID_ARGUMENT", $"{name} must be a non-empty string.");
        return v.GetString()!;
    }
    public bool Has(string name) => value.TryGetProperty(name, out _);
    public bool Bool(string name) => !value.TryGetProperty(name, out var v) ? false : v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : throw new ToolException("INVALID_ARGUMENT", $"{name} must be boolean.");
    public int Int(string name, int fallback, int min, int max)
    {
        if (!value.TryGetProperty(name, out var v)) return fallback;
        if (!v.TryGetInt32(out var n) || n < min || n > max) throw new ToolException("INVALID_ARGUMENT", $"{name} must be between {min} and {max}.");
        return n;
    }
    public string[] Strings(string name, string[] fallback)
    {
        if (!value.TryGetProperty(name, out var v)) return fallback;
        if (v.ValueKind != JsonValueKind.Array || v.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(x.GetString()))) throw new ToolException("INVALID_ARGUMENT", $"{name} must be an array of non-empty strings.");
        return v.EnumerateArray().Select(x => x.GetString()!).ToArray();
    }
}
