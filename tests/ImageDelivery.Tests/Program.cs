using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ImageDelivery;
using SkiaSharp;

var root = Path.GetFullPath(args[0]);
var executable = args.Length > 1 ? Path.GetFullPath(args[1]) : Path.Combine(root, "src", "ImageDelivery", "bin", "Release", "net10.0", "win-x64", "ImageDelivery.exe");
var run = Path.Combine(root, "tests", "artifacts", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff"));
Directory.CreateDirectory(run);
var source = Path.Combine(run, "input"); Directory.CreateDirectory(source);
List<string> log = [];
OperationIdTests.Run();
var checks = 0;
void Assert(bool condition, string text)
{
    if (!condition) throw new Exception("FAIL: " + text);
    checks++; Console.WriteLine("PASS " + text);
}
string Write(string name, object value)
{
    var path = Path.Combine(run, name); File.WriteAllText(path, ImageDelivery.Json.Serialize(value)); return path;
}
void Fixture(string name, int width, int height, SKEncodedImageFormat format, bool noise)
{
    using var bitmap = new SKBitmap(width, height);
    var random = new Random(42);
    for (var y = 0; y < height; y++) for (var x = 0; x < width; x++) bitmap.SetPixel(x, y, noise ? new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)) : new SKColor((byte)(x % 256), (byte)(y % 256), 150, (byte)(x % 2 == 0 ? 255 : 128)));
    using var image = SKImage.FromBitmap(bitmap); using var data = image.Encode(format, 90); File.WriteAllBytes(Path.Combine(source, name), data.ToArray());
}
Fixture("front.png", 320, 180, SKEncodedImageFormat.Png, false);
Fixture("back.jpg", 180, 320, SKEncodedImageFormat.Jpeg, true);
Fixture("detail.webp", 200, 200, SKEncodedImageFormat.Webp, false);
var originals = Directory.GetFiles(source).ToDictionary(p => p, Paths.Hash);
var preset = new Preset(1, "test", Images.Formats, new Resize(128, 128, "pad", false, "#FFFFFF"), new ImageDelivery.Encoding("jpeg", 85, 60, 30000), new Naming("sku", 1, 2));
var presetPath = Write("preset.json", preset);
var mapPath = Write("sku-map.json", new SkuMap(1, Directory.GetFiles(source).Select(p => new SkuEntry(Path.GetFileName(p), "=SKU001")).ToArray()));
var output = Path.Combine(run, "output");
object ProcessArgs(string dest, string pp, bool dry = false) => new { source_directory = source, output_directory = dest, preset_path = pp, sku_map_path = mapPath, dry_run = dry };
using var client = new Client(executable, Path.Combine(run, "state"), false, log);
var init = client.Rpc("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "integration-test", version = "1" } });
Assert(init.GetProperty("protocolVersion").GetString() == "2025-06-18", "MCP initialize");
Assert(init.GetProperty("serverInfo").GetProperty("version").GetString() == "0.1.2", "packaged MCP server reports version 0.1.2");
client.Notify("notifications/initialized");
var tools = client.Rpc("tools/list", new { }).GetProperty("tools");
Assert(tools.GetArrayLength() == 4, "exactly four tools discovered");
Directory.CreateDirectory(Path.Combine(root, "schemas"));
File.WriteAllText(Path.Combine(root, "schemas", "tools.schema.json"), tools.GetRawText());
var listed = client.Call("list_images", new { directory = source });
Assert(listed.GetProperty("images").GetArrayLength() == 3, "list_images finds JPEG, PNG, WebP");
Assert(listed.GetProperty("images")[0].GetProperty("width").GetInt32() == 180, "list_images reads dimensions");
var page = client.Call("list_images", new { directory = source, limit = 2 });
Assert(page.GetProperty("next_offset").GetInt32() == 2, "list_images pagination");
client.Error("list_images", new { directory = source, typo = true }, "INVALID_ARGUMENT"); checks++;
var plan = client.Call("process_images", ProcessArgs(output, presetPath, true));
Assert(plan.GetProperty("status").GetString() == "planned" && !Directory.Exists(output) && !Directory.Exists(Path.Combine(run, "state")), "tool dry_run makes no output or state writes");
var completed = client.Call("process_images", ProcessArgs(output, presetPath));
var id = completed.GetProperty("operation_id").GetString()!;
Assert(completed.GetProperty("status").GetString() == "completed" && completed.GetProperty("summary").GetProperty("succeeded").GetInt32() == 3, "process_images creates three SKU-named JPEGs");
Assert(Directory.GetFiles(output).All(p => p.EndsWith(".jpg") && Images.Info(p, output).Width == 128 && Images.Info(p, output).Height == 128), "outputs have requested JPEG format and 128x128 dimensions");
client.Error("process_images", ProcessArgs(output, presetPath), "OUTPUT_EXISTS"); checks++;
client.Error("process_images", new { source_directory = source, output_directory = Path.Combine(run, "escape"), preset_path = presetPath, files = new[] { "../preset.json" }, sku_map_path = mapPath }, "INVALID_PATH"); checks++;
var preview = client.Call("verify_output", new { operation_id = id, dry_run = true });
Assert(preview.GetProperty("status").GetString() == "passed" && !File.Exists(Path.Combine(output, "verification.csv")), "verify_output dry_run checks without writing CSV");
var verified = client.Call("verify_output", new { operation_id = id });
var report = verified.GetProperty("report_path").GetString()!;
var reportBytes = File.ReadAllBytes(report);
Assert(verified.GetProperty("status").GetString() == "passed" && reportBytes.Take(3).SequenceEqual(new byte[] { 239, 187, 191 }), "verify_output passes and writes UTF-8 BOM CSV");
Assert(File.ReadAllText(report).Contains("'=SKU001"), "CSV neutralizes formula-leading SKU text");
File.Copy(report, Path.Combine(run, "verification-evidence.csv"));
client.Error("verify_output", new { operation_id = id }, "REPORT_EXISTS"); checks++;
var undoPlan = client.Call("undo_last", new { expected_operation_id = id, dry_run = true });
Assert(undoPlan.GetProperty("status").GetString() == "planned" && File.Exists(report), "undo_last dry_run preserves files");
client.Error("undo_last", new { expected_operation_id = Guid.NewGuid().ToString("N") }, "OPERATION_MISMATCH"); checks++;
var changedPath = Directory.GetFiles(output, "*.jpg")[0];
var before = File.ReadAllBytes(changedPath); File.AppendAllText(changedPath, "changed");
var blocked = client.Call("undo_last", new { expected_operation_id = id });
Assert(blocked.GetProperty("status").GetString() == "blocked" && Directory.GetFiles(output).Length == 4, "modified output blocks whole undo preflight");
var mismatch = client.Call("verify_output", new { operation_id = id, report_path = Path.Combine(output, "other.csv"), dry_run = true });
Assert(mismatch.GetProperty("status").GetString() == "failed", "verify_output detects changed hash");
File.WriteAllBytes(changedPath, before);
var extra = Path.Combine(output, "user-note.txt"); File.WriteAllText(extra, "keep me");
var extraCheck = client.Call("verify_output", new { operation_id = id, report_path = Path.Combine(output, "other.csv"), dry_run = true });
Assert(extraCheck.GetProperty("summary").GetProperty("unexpected").GetInt32() == 1, "verify_output reports unexpected files");
var undone = client.Call("undo_last", new { expected_operation_id = id });
Assert(undone.GetProperty("status").GetString() == "undone" && Directory.GetFiles(output).SequenceEqual(new[] { extra }), "undo_last removes batch images and CSV, preserves unrelated file");
Assert(originals.All(kv => Paths.Hash(kv.Key) == kv.Value), "all original image hashes unchanged");

var strict = Write("strict.json", preset with { Encoding = preset.Encoding with { MaxBytes = 10 } });
var strictResult = client.Call("process_images", ProcessArgs(Path.Combine(run, "strict-output"), strict));
var strictId = strictResult.GetProperty("operation_id").GetString()!;
Assert(strictResult.GetProperty("summary").GetProperty("noncompliant").GetInt32() == 3, "impossible byte limit marks all outputs noncompliant");
var strictVerify = client.Call("verify_output", new { operation_id = strictId });
Assert(strictVerify.GetProperty("status").GetString() == "failed", "noncompliant batch fails verification");
client.Call("undo_last", new { expected_operation_id = strictId });
Assert(!Directory.Exists(Path.Combine(run, "strict-output")), "undo removes empty batch directory");

foreach (var (format, mode) in new[] { ("webp", "fit"), ("png", "crop") })
{
    var variant = Write(format + ".json", preset with { Encoding = preset.Encoding with { Format = format, MaxBytes = null }, Resize = preset.Resize with { Mode = mode } });
    var result = client.Call("process_images", ProcessArgs(Path.Combine(run, format + "-output"), variant));
    var variantId = result.GetProperty("operation_id").GetString()!;
    Assert(result.GetProperty("status").GetString() == "completed", format + " encoding with " + mode + " resize");
    Assert(client.Call("verify_output", new { operation_id = variantId }).GetProperty("status").GetString() == "passed", format + " output verifies");
    client.Call("undo_last", new { expected_operation_id = variantId });
}
var cliDryOutput = Path.Combine(run, "cli-dry-output");
var cliDryState = Path.Combine(run, "cli-dry-state");
using (var dryClient = new Client(executable, cliDryState, true, log))
{
    var dryResult = dryClient.Call("process_images", ProcessArgs(cliDryOutput, presetPath, false));
    Assert(dryResult.GetProperty("status").GetString() == "planned" && !Directory.Exists(cliDryOutput) && !Directory.Exists(cliDryState), "--dry-run overrides dry_run:false and creates no state");
}
// Test forced read-only mode for verification and undo on a real batch.
var finalOutput = Path.Combine(run, "cli-readonly-output");
var finalBatch = client.Call("process_images", ProcessArgs(finalOutput, presetPath));
var finalId = finalBatch.GetProperty("operation_id").GetString()!;
using (var dryClient = new Client(executable, Path.Combine(run, "state"), true, log))
{
    Assert(dryClient.Call("verify_output", new { operation_id = finalId }).GetProperty("report_path").ValueKind == JsonValueKind.Null, "--dry-run suppresses CSV writes");
    Assert(dryClient.Call("undo_last", new { expected_operation_id = finalId }).GetProperty("status").GetString() == "planned" && Directory.GetFiles(finalOutput).Length == 3, "--dry-run suppresses undo deletions");
}
client.Call("undo_last", new { expected_operation_id = finalId });
Assert(originals.All(kv => Paths.Hash(kv.Key) == kv.Value), "source hashes still unchanged after every batch");

// User-reported regressions: four-image workflow, state/ID consistency and interruption recovery.
List<string> evidence = [];
void Evidence(string label, object value)
{
    var line = label + ": " + ImageDelivery.Json.Serialize(value);
    evidence.Add(line); Console.WriteLine(line);
}
var processSchema = tools.EnumerateArray().Single(t => t.GetProperty("name").GetString() == "process_images").GetProperty("inputSchema");
Assert(processSchema.GetProperty("required").EnumerateArray().Any(v => v.GetString() == "sku_map_path"), "sku_map_path is required in tools/list");
Evidence("tools/list process_images.inputSchema", processSchema);
source = Path.Combine(run, "four-input"); Directory.CreateDirectory(source);
for (var i = 1; i <= 4; i++) Fixture($"photo{i}.jpg", 900, 900, SKEncodedImageFormat.Jpeg, i % 2 == 0);
var fourOriginals = Directory.GetFiles(source).ToDictionary(p => p, Paths.Hash);
mapPath = Write("four-sku-map.json", new SkuMap(1, Enumerable.Range(1, 4).Select(i => new SkuEntry($"photo{i}.jpg", $"A{i:D3}")).ToArray()));
presetPath = Path.Combine(root, "presets", "square-jpeg.json");
var fourOutput = Path.Combine(run, "existing-empty-output"); Directory.CreateDirectory(fourOutput);
var fourState = Path.Combine(run, "relative-state"); Directory.CreateDirectory(fourState);
var relativeState = Path.GetRelativePath(Path.GetDirectoryName(executable)!, fourState);
using var staleLock = new FileStream(Path.Combine(fourState, "writer.lock"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
using (var regression = new Client(executable, relativeState, false, log))
{
    var result = regression.Call("process_images", ProcessArgs(fourOutput, presetPath));
    var fourId = result.GetProperty("operation_id").GetString()!;
    Evidence("process_images", new { status = result.GetProperty("status"), operation_id = fourId, summary = result.GetProperty("summary"), state_directory = result.GetProperty("state_directory"), manifest_path = result.GetProperty("manifest_path") });
    Assert(result.GetProperty("summary").GetProperty("succeeded").GetInt32() == 4 && result.GetProperty("state_directory").GetString() == fourState, "exclusive stale writer.lock ignored; relative state resolves against EXE; existing empty output accepted");
    Evidence("state arguments", new { supplied = relativeState, resolved = fourState, writer_lock = "held open by test with FileShare.None" });
    using (var dir = Process.Start(new ProcessStartInfo("cmd.exe") { Arguments = $"/d /c dir /b \"{fourOutput}\"", RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!)
    {
        var text = dir.StandardOutput.ReadToEnd(); dir.WaitForExit();
        Evidence("cmd dir /b", text.Trim().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        Assert(dir.ExitCode == 0, "cmd dir lists actual output files");
    }
    var specs = regression.Call("list_images", new { directory = fourOutput });
    Evidence("output dimensions", specs.GetProperty("images").EnumerateArray().Select(i => new { name = Path.GetFileName(i.GetProperty("path").GetString()), width = i.GetProperty("width").GetInt32(), height = i.GetProperty("height").GetInt32(), bytes = i.GetProperty("bytes").GetInt64() }).ToArray());
    Assert(specs.GetProperty("images").EnumerateArray().All(i => i.GetProperty("width").GetInt32() == 1200 && i.GetProperty("height").GetInt32() == 1200), "four 900x900 images produce 1200x1200 outputs");
    regression.Error("process_images", ProcessArgs(fourOutput, presetPath), "OUTPUT_EXISTS"); checks++;
    regression.Error("process_images", new { source_directory = source, output_directory = Path.Combine(run, "missing-map"), preset_path = presetPath }, "INVALID_ARGUMENT"); checks++;
    var verifiedFour = regression.Call("verify_output", new { operation_id = fourId });
    Evidence("verify_output exact returned ID", new { operation_id = verifiedFour.GetProperty("operation_id"), status = verifiedFour.GetProperty("status"), operation_status = verifiedFour.GetProperty("operation_status"), summary = verifiedFour.GetProperty("summary"), report_path = verifiedFour.GetProperty("report_path") });
    Assert(verifiedFour.GetProperty("status").GetString() == "passed", "verify_output accepts exact ID returned by process_images");
    File.Copy(verifiedFour.GetProperty("report_path").GetString()!, Path.Combine(run, "four-verification-evidence.csv"));
    var normalized = regression.Call("verify_output", new { operation_id = "  " + Guid.ParseExact(fourId, "N").ToString("B").ToUpperInvariant() + "  ", dry_run = true, report_path = Path.Combine(fourOutput, "normalization.csv") });
    Assert(normalized.GetProperty("operation_id").GetString() == fourId, "braces, hyphens, uppercase and whitespace normalize to returned ID");
    regression.Error("verify_output", new { operation_id = fourId[..8] + "…", dry_run = true }, "INVALID_OPERATION_ID"); checks++;
    using (var wrongState = new Client(executable, Path.Combine(run, "wrong-state"), false, log))
    {
        var error = wrongState.Rpc("tools/call", new { name = "verify_output", arguments = new { operation_id = fourId, dry_run = true } });
        Evidence("wrong state diagnostic", error.GetProperty("structuredContent"));
        Assert(error.GetProperty("structuredContent").GetProperty("error").GetProperty("message").GetString()!.Contains("same --state-dir"), "missing ID diagnostic identifies resolved state directory");
    }
    var store = new OperationStore(fourState);
    using (store.Lock())
    {
        regression.Error("process_images", ProcessArgs(Path.Combine(run, "busy-output"), presetPath), "BUSY"); checks++;
    }
    var undoFour = regression.Call("undo_last", new { expected_operation_id = fourId });
    Evidence("undo_last", undoFour);
    Assert(undoFour.GetProperty("status").GetString() == "undone" && Directory.Exists(fourOutput) && !Directory.EnumerateFileSystemEntries(fourOutput).Any(), "undo preserves pre-existing empty output directory");
    Evidence("after undo", new { output_directory_exists = Directory.Exists(fourOutput), remaining_files = Directory.GetFiles(fourOutput).Length, source_images_unchanged = fourOriginals.All(p => Paths.Hash(p.Key) == p.Value) });
}
var stateBlocker = Write("state-is-a-file", new { not = "a directory" });
using (var blockedState = new Client(executable, stateBlocker, false, log))
{
    var error = blockedState.Rpc("tools/call", new { name = "process_images", arguments = ProcessArgs(Path.Combine(run, "state-error-output"), presetPath) });
    Evidence("unwritable state diagnostic", error.GetProperty("structuredContent"));
    Assert(error.GetProperty("structuredContent").GetProperty("error").GetProperty("code").GetString() == "STATE_DIRECTORY_UNWRITABLE", "state write failures have a specific diagnostic");
}
using (var creationFailure = new Client(executable, Path.Combine(run, "creation-failure-state"), false, log))
{
    // Parent is a regular file: preflight succeeds, actual Directory.CreateDirectory must fail.
    var failed = creationFailure.Call("process_images", ProcessArgs(Path.Combine(stateBlocker, "output"), presetPath));
    var failedId = failed.GetProperty("operation_id").GetString()!;
    var checkedFailure = creationFailure.Call("verify_output", new { operation_id = failedId });
    Evidence("output creation failure", new { operation_id = failedId, process_status = failed.GetProperty("status"), verify_status = checkedFailure.GetProperty("status"), operation_status = checkedFailure.GetProperty("operation_status"), summary = checkedFailure.GetProperty("summary"), report_path = checkedFailure.GetProperty("report_path") });
    Assert(failed.GetProperty("status").GetString() == "failed" && checkedFailure.GetProperty("operation_status").GetString() == "failed", "batch-level output creation failure is finalized and queryable");
}
source = Path.Combine(run, "failed-input"); Directory.CreateDirectory(source);
File.WriteAllText(Path.Combine(source, "broken.jpg"), "not an image");
mapPath = Write("failed-sku-map.json", new SkuMap(1, [new("broken.jpg", "BROKEN")]));
var recoveryState = Path.Combine(run, "recovery-state");
using (var recovery = new Client(executable, recoveryState, false, log))
{
    var failed = recovery.Call("process_images", ProcessArgs(Path.Combine(run, "failed-output"), presetPath));
    var failedId = failed.GetProperty("operation_id").GetString()!;
    var failedVerify = recovery.Call("verify_output", new { operation_id = failedId });
    Evidence("failed batch process", new { operation_id = failedId, status = failed.GetProperty("status"), summary = failed.GetProperty("summary") });
    Evidence("failed batch verify", new { operation_id = failedId, status = failedVerify.GetProperty("status"), operation_status = failedVerify.GetProperty("operation_status"), summary = failedVerify.GetProperty("summary") });
    Assert(failedVerify.GetProperty("operation_status").GetString() == "failed", "failed batch remains queryable and verifies as failed");
    // Simulate the atomic-write interruption window: a complete orphan .json.tmp with no final manifest.
    var tempOp = ImageDelivery.Json.Read<Operation>(failed.GetProperty("manifest_path").GetString()!);
    tempOp.Id = Guid.NewGuid().ToString("N"); tempOp.Status = "running"; tempOp.Created = DateTimeOffset.UtcNow; tempOp.Reports = [];
    tempOp.OutputDirectory = Path.Combine(run, "never-created-output");
    tempOp.Items[0].OutputPath = Path.Combine(tempOp.OutputDirectory, "BROKEN_01.jpg"); tempOp.Items[0].Status = "planned";
    var orphanPath = Path.Combine(recoveryState, tempOp.Id + ".json.tmp"); File.WriteAllText(orphanPath, ImageDelivery.Json.Serialize(tempOp));
    recovery.Call("verify_output", new { operation_id = tempOp.Id, dry_run = true });
    Assert(!File.Exists(Path.Combine(recoveryState, tempOp.Id + ".json")) && File.Exists(orphanPath), "dry-run diagnoses orphan manifest without writing recovery");
    var orphanVerify = recovery.Call("verify_output", new { operation_id = tempOp.Id });
    Evidence("orphan tmp recovery", new { operation_id = tempOp.Id, status = orphanVerify.GetProperty("status"), operation_status = orphanVerify.GetProperty("operation_status"), issues = orphanVerify.GetProperty("issues"), summary = orphanVerify.GetProperty("summary"), report_path = orphanVerify.GetProperty("report_path") });
    Assert(File.Exists(Path.Combine(recoveryState, tempOp.Id + ".json")) && !File.Exists(orphanPath) && orphanVerify.GetProperty("operation_status").GetString() == "failed", "orphan temporary manifest recovered, persisted as failed, and verified without output directory");
    var corruptId = Guid.NewGuid().ToString("N");
    var corruptPath = Path.Combine(recoveryState, corruptId + ".json");
    File.WriteAllText(corruptPath, "{\"id\":");
    recovery.Error("verify_output", new { operation_id = corruptId }, "CORRUPT_MANIFEST"); checks++;
    Assert(File.ReadAllText(corruptPath) == "{\"id\":", "corrupt manifest bytes retained");
}
// Kill a server after its running manifest appears, then verify through a fresh process.
source = Path.Combine(run, "interrupt-input"); Directory.CreateDirectory(source);
for (var i = 1; i <= 24; i++) File.Copy(fourOriginals.Keys.Last(), Path.Combine(source, $"photo{i:D2}.jpg"));
mapPath = Write("interrupt-sku-map.json", new SkuMap(1, Enumerable.Range(1, 24).Select(i => new SkuEntry($"photo{i:D2}.jpg", $"INT{i:D2}")).ToArray()));
var interruptState = Path.Combine(run, "interrupt-state");
string interruptedId;
using (var interrupted = new Client(executable, interruptState, false, log))
    interruptedId = interrupted.KillDuringProcess(ProcessArgs(Path.Combine(run, "interrupt-output"), presetPath), interruptState);
using (var restarted = new Client(executable, interruptState, false, log))
{
    var recovered = restarted.Call("verify_output", new { operation_id = interruptedId });
    Evidence("killed process recovery", new { operation_id = interruptedId, status = recovered.GetProperty("status"), operation_status = recovered.GetProperty("operation_status"), issues = recovered.GetProperty("issues"), summary = recovered.GetProperty("summary") });
    Assert(recovered.GetProperty("operation_status").GetString() == "failed" && ImageDelivery.Json.Read<Operation>(Path.Combine(interruptState, interruptedId + ".json")).Status == "failed", "actually terminated process recovers as failed on next verify");
}
File.WriteAllLines(Path.Combine(run, "regression-evidence.txt"), evidence, new UTF8Encoding(false));
File.WriteAllLines(Path.Combine(run, "mcp-transcript.jsonl"), log, new UTF8Encoding(false));
File.WriteAllText(Path.Combine(run, "summary.txt"), $"PASS: {checks} checks\nExecutable: {executable}\nArtifacts: {run}\n");
Console.WriteLine($"PASS: {checks} checks\nArtifacts: {run}");

sealed class Client : IDisposable
{
    private readonly Process process;
    private readonly List<string> log;
    private readonly Task<string> stderr;
    private int sequence;
    private bool killed;
    public Client(string exe, string state, bool dry, List<string> log)
    {
        this.log = log;
        var start = new ProcessStartInfo(exe) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = new UTF8Encoding(false), StandardInputEncoding = new UTF8Encoding(false) };
        start.ArgumentList.Add("--state-dir"); start.ArgumentList.Add(state);
        if (dry) start.ArgumentList.Add("--dry-run");
        process = Process.Start(start)!;
        stderr = process.StandardError.ReadToEndAsync();
    }
    public JsonElement Rpc(string method, object parameters)
    {
        var request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = ++sequence, method, @params = parameters });
        log.Add(request); process.StandardInput.WriteLine(request); process.StandardInput.Flush();
        var line = process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(45)).GetAwaiter().GetResult() ?? throw new Exception("Server exited unexpectedly: " + stderr.Result);
        log.Add(line);
        using var doc = JsonDocument.Parse(line);
        if (doc.RootElement.TryGetProperty("error", out var error)) throw new Exception(error.GetRawText());
        return doc.RootElement.GetProperty("result").Clone();
    }
    public void Notify(string method) { process.StandardInput.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", method })); process.StandardInput.Flush(); }
    public string KillDuringProcess(object arguments, string state)
    {
        var request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = ++sequence, method = "tools/call", @params = new { name = "process_images", arguments } });
        log.Add(request); process.StandardInput.WriteLine(request); process.StandardInput.Flush();
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(45))
        {
            var manifest = Directory.Exists(state) ? Directory.GetFiles(state, "*.json").FirstOrDefault() : null;
            if (manifest != null)
            {
                process.Kill(); process.WaitForExit(10000); killed = true;
                var op = ImageDelivery.Json.Read<Operation>(manifest);
                if (op.Status != "running") throw new Exception("Interrupt test missed the active processing window.");
                return op.Id;
            }
            Thread.Sleep(1);
        }
        throw new Exception("No running manifest appeared before timeout.");
    }
    public JsonElement Call(string name, object arguments)
    {
        var result = Rpc("tools/call", new { name, arguments });
        if (result.GetProperty("isError").GetBoolean()) throw new Exception(result.GetRawText());
        var value = result.GetProperty("structuredContent").Clone();
        if (value.TryGetProperty("operation_id", out var id) && id.ValueKind == JsonValueKind.String)
        {
            OperationIds.RequireCanonical(id.GetString()!);
            using var text = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
            if (text.RootElement.GetProperty("operation_id").GetString() != id.GetString())
                throw new Exception("MCP text and structuredContent operation IDs differ.");
            if (name == "process_images")
            {
                var manifest = ImageDelivery.Json.Read<Operation>(value.GetProperty("manifest_path").GetString()!);
                if (manifest.Id != id.GetString() || Path.GetFileNameWithoutExtension(value.GetProperty("manifest_path").GetString()) != id.GetString())
                    throw new Exception("Returned operation ID differs from manifest ID or filename.");
            }
        }
        return value;
    }
    public void Error(string name, object arguments, string expected)
    {
        var result = Rpc("tools/call", new { name, arguments });
        if (!result.GetProperty("isError").GetBoolean() || result.GetProperty("structuredContent").GetProperty("error").GetProperty("code").GetString() != expected) throw new Exception("Expected " + expected + ": " + result);
        Console.WriteLine("PASS expected error " + expected);
    }
    public void Dispose()
    {
        if (killed) { process.Dispose(); return; }
        process.StandardInput.Close();
        if (!process.WaitForExit(10000)) { process.Kill(); throw new Exception("Server did not exit on EOF."); }
        var errors = stderr.GetAwaiter().GetResult();
        if (process.ExitCode != 0 || !string.IsNullOrWhiteSpace(errors)) throw new Exception("Server stderr/exit: " + errors);
        process.Dispose();
    }
}
