namespace NovaTouchUpdater;

internal static class HostColumnSettings
{
    internal static string[] Defaults => ["include", "hostname", "rk", "connection", "payment", "fiscal", "serversuite", "ntc", "pos", "information", "result"];

    internal static string[] Normalize(IEnumerable<string>? columns)
    {
        string[] known = [.. Defaults, "dotnet48", "ksm", "ntv", "oman"];
        return columns is null ? Defaults : columns
            .Select(name => known.FirstOrDefault(key => key.Equals(name?.Trim(), StringComparison.OrdinalIgnoreCase)))
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
