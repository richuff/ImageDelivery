namespace ImageDelivery;

public static class ToolSchemas
{
    static object S(string description = "") => new { type = "string", description };
    static object B() => new { type = "boolean", @default = false };
    static object I(int min, int max, int value) => new { type = "integer", minimum = min, maximum = max, @default = value };
    static object A(object items) => new { type = "array", items };
    static object O(Dictionary<string, object> properties, params string[] required) => new { type = "object", properties, required, additionalProperties = false };
    static object NullableString() => new { type = new[] { "string", "null" } };
    static object AnyObject() => new { type = "object" };
    static object Output(Dictionary<string, object> properties) => new
    {
        type = "object", properties = properties.Concat(new Dictionary<string, object> { ["error"] = O(new() { ["code"] = S(), ["message"] = S(), ["details"] = AnyObject() }, "code", "message", "details") }).ToDictionary(),
        anyOf = new object[] { new { required = properties.Keys.ToArray() }, new { required = new[] { "error" } } }, additionalProperties = false
    };
    public static object[] All =>
    [
        Tool("list_images", "Read JPEG/PNG/static WebP image specifications from a local directory. Does not follow reparse points.",
            O(new() { ["directory"] = S("Absolute local directory"), ["recursive"] = B(), ["formats"] = A(new { type = "string", @enum = Images.Formats }), ["offset"] = I(0, int.MaxValue, 0), ["limit"] = I(1, 1000, 100) }, "directory"),
            Output(new() { ["directory"] = S(), ["total_candidates"] = new { type = "integer" }, ["images"] = A(AnyObject()), ["errors"] = A(AnyObject()), ["next_offset"] = new { type = new[] { "integer", "null" } } }), true),
        Tool("process_images", "Process a batch into an absent or empty directory using a JSON preset. Never overwrites existing files. dry_run validates without writing or predicting encoded size.",
            O(new() { ["source_directory"] = S(), ["output_directory"] = S("Absolute local directory, absent or empty. Non-empty directories are rejected."), ["preset_path"] = S(), ["files"] = A(S("Relative source path")), ["recursive"] = B(), ["sku_map_path"] = S("Required absolute path to JSON: {\"schema_version\":1,\"items\":[{\"source\":\"front.jpg\",\"sku\":\"A001\"}]}. source is relative to source_directory. Every selected image needs a mapping for SKU naming. For original naming supply items: []."), ["dry_run"] = B() }, "source_directory", "output_directory", "preset_path", "sku_map_path"),
            Output(new() { ["status"] = S(), ["operation_id"] = NullableString(), ["output_directory"] = S(), ["preset_sha256"] = S(), ["summary"] = AnyObject(), ["items"] = A(AnyObject()), ["manifest_path"] = NullableString(), ["state_directory"] = S(), ["issues"] = A(AnyObject()) }), false),
        Tool("verify_output", "Verify a recorded batch against its immutable preset snapshot and file hashes; optionally write a NEW Excel-friendly CSV report.",
            O(new() { ["operation_id"] = S("Complete 32-character hexadecimal ID returned by process_images; hyphenated/braced GUIDs and surrounding whitespace accepted. Use the same --state-dir. Never truncate the ID."), ["report_path"] = S(), ["dry_run"] = B() }, "operation_id"),
            Output(new() { ["operation_id"] = S(), ["operation_status"] = S(), ["state_directory"] = S(), ["manifest_path"] = S(), ["issues"] = A(AnyObject()), ["status"] = S(), ["summary"] = AnyObject(), ["report_path"] = NullableString(), ["results"] = A(AnyObject()) }), false),
        Tool("undo_last", "Undo only the most recent active batch. Deletes only recorded, unmodified outputs and reports. Changed files block the whole preflight. Never modifies originals.",
            O(new() { ["expected_operation_id"] = S(), ["dry_run"] = B() }, "expected_operation_id"),
            Output(new() { ["operation_id"] = S(), ["status"] = S(), ["files"] = A(AnyObject()), ["issues"] = A(AnyObject()) }), false, true)
    ];
    static object Tool(string name, string description, object inputSchema, object outputSchema, bool readOnly, bool destructive = false) => new
    {
        name, description, inputSchema, outputSchema,
        annotations = new { readOnlyHint = readOnly, destructiveHint = destructive, idempotentHint = readOnly, openWorldHint = false }
    };
}
