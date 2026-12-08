namespace SteamDownloader.Helpers;

internal static class Utils
{
    public static string MakeQueryParams(params KeyValuePair<string, string?>[] keyValuePairs)
    {
        return string.Join('&', keyValuePairs
            .Where(v => v.Value is not null)
            .Select(v => $"{Uri.EscapeDataString(v.Key)}={Uri.EscapeDataString(v.Value!)}"));
    }
}
