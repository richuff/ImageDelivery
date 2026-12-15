namespace ImageDelivery;

public static class OperationIds
{
    // GUID N format preserves every leading zero and always uses lowercase hexadecimal.
    public static string NewId() => Format(Guid.NewGuid());

    public static string Format(Guid value) => RequireCanonical(value.ToString("N"));

    public static string RequireCanonical(string id)
    {
        if (id.Length != 32 || id.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new ToolException("INVALID_GENERATED_OPERATION_ID", "Internal operation ID must contain exactly 32 lowercase hexadecimal characters. No shortened ID will be saved or returned.");
        return id;
    }
}
