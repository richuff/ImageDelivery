using System.Text;
using System.Text.Json;
using ImageDelivery;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
string state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ImageDelivery");
bool dryRun = false;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--dry-run": dryRun = true; break;
        case "--state-dir" when i + 1 < args.Length: state = args[++i]; break;
        case "--help": Console.Error.WriteLine("ImageDelivery [--state-dir PATH] [--dry-run]\nRelative state paths resolve against the EXE directory. MCP JSON-RPC over stdio. stdout is reserved for protocol messages."); return;
        default: Console.Error.WriteLine($"Unknown or incomplete option: {args[i]}"); Environment.ExitCode = 2; return;
    }
}
DeliveryService service;
try { service = new DeliveryService(state, dryRun); }
catch (Exception ex) { Console.Error.WriteLine(ex.Message); Environment.ExitCode = 2; return; }

// MCP stdio transport: one UTF-8 JSON-RPC message per line; no stdout logging.
while (await Console.In.ReadLineAsync() is { } line)
{
    if (string.IsNullOrWhiteSpace(line)) continue;
    JsonElement? id = null;
    try
    {
        using var document = JsonDocument.Parse(line);
        var request = document.RootElement;
        if (request.ValueKind != JsonValueKind.Object || !request.TryGetProperty("jsonrpc", out var version) || version.GetString() != "2.0" || !request.TryGetProperty("method", out var methodNode) || methodNode.ValueKind != JsonValueKind.String)
        { await ReplyError(null, -32600, "Invalid JSON-RPC request."); continue; }
        if (!request.TryGetProperty("id", out var requestId)) continue; // Notifications have no reply.
        id = requestId.Clone();
        var method = methodNode.GetString();
        var parameters = request.TryGetProperty("params", out var p) ? p : JsonSerializer.SerializeToElement(new { });
        object result;
        switch (method)
        {
            case "initialize":
                var requestedVersion = parameters.TryGetProperty("protocolVersion", out var pv) ? pv.GetString() : null;
                var protocol = requestedVersion is "2024-11-05" or "2025-03-26" or "2025-06-18" ? requestedVersion : "2025-06-18";
                result = new { protocolVersion = protocol, capabilities = new { tools = new { listChanged = false } }, serverInfo = new { name = "image-delivery", version = "0.1.2" }, instructions = "Local image delivery tools. Use absolute tool paths. Output directories must be absent or empty. sku_map_path is required. Preserve the complete operation_id and use the same --state-dir for verification and undo; relative --state-dir resolves against the EXE directory." };
                break;
            case "ping": result = new { }; break;
            case "tools/list": result = new { tools = ToolSchemas.All }; break;
            case "tools/call":
                try
                {
                    var name = parameters.GetProperty("name").GetString() ?? "";
                    var arguments = parameters.TryGetProperty("arguments", out var argumentsNode) ? argumentsNode : JsonSerializer.SerializeToElement(new { });
                    var value = service.Call(name, arguments);
                    // structuredContent uses snake_case; MCP protocol property names remain camelCase.
                    result = new { content = new[] { new { type = "text", text = Json.Serialize(value) } }, structuredContent = JsonSerializer.SerializeToElement(value, Json.Options), isError = false };
                }
                catch (Exception ex)
                {
                    var code = ex is ToolException te ? te.Code : ex is JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException ? "INVALID_ARGUMENT" : "IO_ERROR";
                    var error = new { error = new { code, message = ex.Message, details = new { } } };
                    result = new { content = new[] { new { type = "text", text = Json.Serialize(error) } }, structuredContent = error, isError = true };
                }
                break;
            default: await ReplyError(id, -32601, "Method not found."); continue;
        }
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }));
        await Console.Out.FlushAsync();
    }
    catch (JsonException) { await ReplyError(id, -32700, "Parse error."); }
    catch (Exception ex) { Console.Error.WriteLine(ex.Message); await ReplyError(id, -32602, "Invalid request parameters."); }
}
static async Task ReplyError(JsonElement? id, int code, string message)
{
    await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } }));
    await Console.Out.FlushAsync();
}
