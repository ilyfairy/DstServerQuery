namespace SteamDownloader.Helpers;

public static class SteamHelper
{
    /// <summary>
    /// 拼接root和相对路径, 结果不在root目录内时抛出异常(防止"../"或绝对路径逃逸)
    /// </summary>
    public static string GetSafeFullPath(string root, string relativePath)
    {
        var rootFullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(Path.Combine(rootFullPath, relativePath));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.StartsWith(rootFullPath, comparison))
            throw new InvalidDataException($"非法路径, 不在目标目录内: {relativePath}");
        return fullPath;
    }

    public static async Task<SteamContentServer[]> TestContentServerConnectionAsync(HttpClient httpClient, IEnumerable<SteamContentServer> servers, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        List<SteamContentServer> success = new();
        await Parallel.ForEachAsync(servers, new ParallelOptions() { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken }, async (s, token) =>
        {
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(timeout);
            try
            {
                using var response = await httpClient.GetAsync(s.Url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                response.EnsureSuccessStatusCode();
            }
            catch (Exception)
            {
                return;
            }
            if(cts.IsCancellationRequested)
            {
                return;
            }

            lock (success)
            {
                success.Add(s);
            }
        }).ConfigureAwait(false);
        return success.ToArray();
    }
}
