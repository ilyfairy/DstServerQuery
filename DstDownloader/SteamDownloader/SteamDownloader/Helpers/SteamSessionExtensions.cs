using SteamKit2;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace SteamDownloader.Helpers;

public static class SteamSessionExtensions
{
    public static async Task<byte[]> DownloadChunkDataWithRetryAsync(this SteamSession steamSession, uint depotId, DepotManifest.ChunkData chunkData, byte[] depotKey, int retry = 3, CancellationToken cancellationToken = default)
    {
        retry = Math.Max(retry, 1);
        for (int i = 1; ; i++)
        {
            try
            {
                return await steamSession.DownloadChunkDataAsync(depotId, chunkData, depotKey, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (i < retry && !cancellationToken.IsCancellationRequested)
            {
                // DownloadChunkDataAsync内部已经换服务器重试过, 这里退避后再试
                await Task.Delay(TimeSpan.FromSeconds(i), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public static async Task DownloadFileDataToStreamAsync(this SteamSession steamSession, Stream stream, uint appId, uint depotId, DepotManifest.FileData fileData, CancellationToken cancellationToken = default)
    {
        var depotKey = await steamSession.GetDepotKeyAsync(appId, depotId).ConfigureAwait(false);
        await DownloadFileDataToStreamAsync(steamSession, stream, depotId, depotKey, fileData, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<byte[]> DownloadFileDataBytesAsync(this SteamSession steamSession, uint depotId, byte[] depotKey, DepotManifest.FileData fileData, CancellationToken cancellationToken = default)
    {
        MemoryStream ms = new((int)fileData.TotalSize);
        await DownloadFileDataToStreamAsync(steamSession, ms, depotId, depotKey, fileData, cancellationToken).ConfigureAwait(false);

        if(ms.Length == ms.Capacity)
        {
            return ms.GetBuffer();
        }
        else
        {
            return ms.ToArray(); // fileData.TotalSize和实际大小不一致
        }
    }

    public static async Task DownloadFileDataToStreamAsync(this SteamSession steamSession, Stream stream, uint depotId, byte[] depotKey, DepotManifest.FileData fileData, CancellationToken cancellationToken = default)
    {
        if (fileData.Flags.HasFlag(EDepotFileFlag.Directory))
            throw new Exception("FileData不是一个文件");

        if (!stream.CanWrite)
            throw new Exception("流无法写入");

        if (fileData.Chunks.Count == 1)
        {
            var data = await steamSession.DownloadChunkDataWithRetryAsync(depotId, fileData.Chunks.First(), depotKey, 3, cancellationToken).ConfigureAwait(false);
            await stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (stream.CanSeek)
        {
            var startOffset = stream.Position;

            using SemaphoreSlim writeLock = new(1);
            var opt = new ParallelOptions()
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = 8,
            };
            await Parallel.ForEachAsync(fileData.Chunks, opt, async (chunk, cancellationToken) =>
            {
                if (cancellationToken.IsCancellationRequested)
                    return;

                var data = await steamSession.DownloadChunkDataWithRetryAsync(depotId, chunk, depotKey, 3, cancellationToken).ConfigureAwait(false);

                try
                {
                    await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                    stream.Position = startOffset + (long)chunk.Offset;
                    await stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    throw;
                }
                finally
                {
                    writeLock.Release();
                }
            });
        }
        else
        {
            foreach (var item in fileData.Chunks.OrderBy(v => v.Offset))
            {
                var data = await steamSession.DownloadChunkDataWithRetryAsync(depotId, item, depotKey, 3, cancellationToken).ConfigureAwait(false);
                await stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public static async Task DownloadFileDataToDirectoryAsync(this SteamSession steamSession, string dir, uint appId, uint depotId, DepotManifest.FileData fileData, CancellationToken cancellationToken = default)
    {
        var path = SteamHelper.GetSafeFullPath(dir, fileData.FileName);
        if (fileData.Flags.HasFlag(EDepotFileFlag.Directory))
        {
            Directory.CreateDirectory(path);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream fs = new(path, FileMode.OpenOrCreate);

        if ((long)fileData.TotalSize == fs.Length)
        {
            var fileSHA1 = await SHA1.HashDataAsync(fs, cancellationToken).ConfigureAwait(false);
            if (fileData.FileHash.SequenceEqual(fileSHA1))
            {
                return;
            }
        }

        // 旧文件可能比新文件长, 先设置长度避免尾部残留
        fs.SetLength((long)fileData.TotalSize);
        fs.Position = 0;
        await steamSession.DownloadFileDataToStreamAsync(fs, appId, depotId, fileData, cancellationToken).ConfigureAwait(false);
    }

    public static async Task DownloadDepotManifestToDirectoryAsync(this SteamSession steamSession, string dir, uint appId, DepotManifest depotManifest, CancellationToken cancellationToken = default)
    {
        var depotKey = await steamSession.GetDepotKeyAsync(appId, depotManifest.DepotID);
        await DownloadDepotManifestToDirectoryAsync(steamSession, dir, depotKey, depotManifest, cancellationToken).ConfigureAwait(false);
    }

    public static Task DownloadDepotManifestToDirectoryAsync(this SteamSession steamSession, string dir, byte[] depotKey, DepotManifest depotManifest, [StringSyntax(StringSyntaxAttribute.Regex)] string pathSearchRegex, CancellationToken cancellationToken = default)
    {
        if (depotManifest.FilenamesEncrypted)
            throw new Exception("DepotManifest没有解密");

        if (depotManifest.Files is null)
            throw new Exception("DepotManifest.Files为null");

        return DownloadDepotManifestToDirectoryAsync(steamSession, dir, depotManifest.DepotID, depotKey, (depotManifest.Files ?? []).Where(v => Regex.IsMatch(v.FileName, pathSearchRegex)), cancellationToken);
    }

    public static Task DownloadDepotManifestToDirectoryAsync(this SteamSession steamSession, string dir, byte[] depotKey, DepotManifest depotManifest, CancellationToken cancellationToken = default)
    {
        if (depotManifest.FilenamesEncrypted)
            throw new Exception("DepotManifest没有解密");

        if (depotManifest.Files is null)
            throw new Exception("DepotManifest.Files为null");

        return DownloadDepotManifestToDirectoryAsync(steamSession, dir, depotManifest.DepotID, depotKey, depotManifest.Files ?? [], cancellationToken);
    }

    public static async Task DownloadDepotManifestToDirectoryAsync(this SteamSession steamSession, string dir, uint depotId, byte[] depotKey, IEnumerable<DepotManifest.FileData> manifestFiles, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(dir);

        var files = new List<DepotManifest.FileData>();
        foreach (var item in manifestFiles)
        {
            if (item.Flags.HasFlag(EDepotFileFlag.Directory))
            {
                Directory.CreateDirectory(SteamHelper.GetSafeFullPath(dir, item.FileName));
            }
            else
            {
                files.Add(item);
            }
        }

        // 按文件大小分组, 大文件并发低, 小文件并发高
        const int _1mb = 1;
        const int _10mb = 2;
        const int _max = 3;
        var sizeGroup = files.GroupBy(v => v.TotalSize switch
        {
            <= 1024 * 1024 => _1mb,
            <= 10 * 1024 * 1024 => _10mb,
            _ => _max,
        }).ToDictionary(v => v.Key);

        if (sizeGroup.TryGetValue(_max, out var maxFiles))
            await ParallelForEachAsync(maxFiles, 1).ConfigureAwait(false);
        if (sizeGroup.TryGetValue(_10mb, out var lFiles))
            await ParallelForEachAsync(lFiles, 3).ConfigureAwait(false);
        if (sizeGroup.TryGetValue(_1mb, out var sFiles))
            await ParallelForEachAsync(sFiles, 10).ConfigureAwait(false);

        Task ParallelForEachAsync(IEnumerable<DepotManifest.FileData> fileDatas, int maxDegreeOfParallelism)
        {
            var opt = new ParallelOptions()
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = maxDegreeOfParallelism,
            };
            return Parallel.ForEachAsync(fileDatas, opt, async (fileData, cancellationToken) =>
            {
                var fullPath = SteamHelper.GetSafeFullPath(dir, fileData.FileName);
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

                // FileShare.Read: 允许读取校验, 但不允许其他写入者同时写入
                using FileStream fs = new(fullPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);

                if (fs.Length == (long)fileData.TotalSize)
                {
                    var fileSHA1 = await SHA1.HashDataAsync(fs, cancellationToken).ConfigureAwait(false);
                    if (fileData.FileHash.SequenceEqual(fileSHA1))
                        return;
                }

                fs.SetLength((long)fileData.TotalSize);
                fs.Position = 0;
                await steamSession.DownloadFileDataToStreamAsync(fs, depotId, depotKey, fileData, cancellationToken).ConfigureAwait(false);
            });
        }
    }
}
