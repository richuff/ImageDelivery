using ImageDelivery;
using System.Text.RegularExpressions;

internal static class OperationIdTests
{
    public static void Run()
    {
        var pattern = new Regex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant);
        for (var i = 0; i < 1000; i++)
        {
            var id = OperationIds.NewId();
            if (id.Length != 32 || !pattern.IsMatch(id))
                throw new Exception($"ID sample {i} is invalid: '{id}', length={id.Length}");
            if (OperationStore.NormalizeId(id) != id)
                throw new Exception($"ID sample {i} is rejected or changed by the verifier: '{id}'");
        }
        foreach (var text in new[] { "00000000000000000000000000000000", "00000000000000000000000000000001", "0123456789abcdef0123456789abcdef" })
            if (OperationIds.Format(Guid.ParseExact(text, "N")) != text)
                throw new Exception("Leading zeros were not preserved: " + text);
        foreach (var malformed in new[] { "951a5e0995f45da8d93e99d505dba9b", new string('a', 33), new string('A', 32), new string('g', 32) })
        {
            try { OperationIds.RequireCanonical(malformed); }
            catch (ToolException e) when (e.Code == "INVALID_GENERATED_OPERATION_ID") { continue; }
            throw new Exception("Internal malformed ID was accepted: " + malformed);
        }
        Console.WriteLine("PASS OperationId unit test: 1000/1000 IDs length=32, lowercase [0-9a-f], verifier round-trip unchanged");
        Console.WriteLine("PASS deterministic leading-zero GUIDs retained; malformed internal IDs rejected");
    }
}
