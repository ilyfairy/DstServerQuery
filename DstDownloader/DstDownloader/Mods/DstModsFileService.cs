using SteamDownloader;
using SteamDownloader.Helpers;
using SteamDownloader.WebApi.Interfaces;
using SteamKit2;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using System.Security.Cryptography;
using System.IO.Compression;
using MoonSharp.Interpreter;
using DstDownloaders.Helpers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Collections;
using SteamDownloader.WebApi;
using System.Buffers;
using DstDownloaders.Converters;

namespace DstDownloaders.Mods;

public class DstModsFileService : IDisposable
{
    public DstDownloader DstSession { get; }

    private readonly ConcurrentDictionary<ulong, InternalCache> _cache = new();
    public StoresCache Cache { get; }

    public TimeSpan CacheExpiration { get; set; } = TimeSpan.FromSeconds(60);

    // 不存在的Mod, 避免每次请求都访问Steam WebApi; 不放进_cache防止任意id让_cache无限增长
    private readonly ConcurrentDictionary<ulong, DateTimeOffset> _notFoundCache = new();
    public TimeSpan NotFoundCacheExpiration { get; set; } = TimeSpan.FromMinutes(10);

    // 同一个Mod目录的读写(Web下载和后台更新)需要拿同一把锁; 按id分段, 锁数量固定
    private readonly SemaphoreSlim[] _modLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();

    /// <summary>
    /// 非UGC Mod zip文件大小上限
    /// </summary>
    public long MaxModFileSize { get; set; } = 1024L * 1024 * 1024;
    public long MaxModInfoFileSize { get; set; } = 1024 * 1024;
    public long MaxModMainFileSize { get; set; } = 16 * 1024 * 1024;

    /// <summary>
    /// 日志回调(消息, 异常), 用于记录后台更新中被跳过的错误
    /// </summary>
    public Action<string, Exception?>? Logger { get; set; }

    public string ModsRoot { get; set; }
    public string StoreFileName { get; init; } = ".store.json";
    public string ManifestFileName { get; init; } = ".manifest.bin";

    public static readonly string ModInfoLuaFileName = "modinfo.lua";
    public static readonly string ModMainLuaFileName = "modmain.lua";

    public bool IsEnableMultiLanguage { get; set; } = false;

    public byte[]? AppDepotKey { get; set; }

    public bool IsDefaultIncludeManifest { get; set; } = false;

    public JsonSerializerOptions JsonOptions { get; }

    public Func<Uri, Uri>? FileUrlProxy => DstSession.FileUrlProxy;

    private StringCacheConverter? _stringCacheConverter;
    public StringCacheConverter? StringCacheConverter
    {
        get => _stringCacheConverter;
        set
        {
            _stringCacheConverter = value;
            if (value is null)
            {
                if (_dstModStoreJsonOptions.Converters.FirstOrDefault(v => v is StringCacheConverter) is { } converter)
                {
                    _dstModStoreJsonOptions.Converters.Remove(converter);
                }
            }
            else
            {
                _dstModStoreJsonOptions.Converters.Add(value);
            }
        }
    }
    private JsonSerializerOptions _dstModStoreJsonOptions = new();

    public DstModsFileService(DstDownloader? dstDownloader, string modsRootDirectory)
    {
        DstSession = dstDownloader ?? new();
        ModsRoot = modsRootDirectory;
        
        JsonOptions = new JsonSerializerOptions(InterfaceBase.JsonOptions);
        JsonOptions.WriteIndented = true;


        LexerGlobalOptions.IgnoreInvalid = InvalidEscapeHandling.Keep;
        LexerGlobalOptions.UnexpectedSymbolHandling = UnexpectedSymbolHandling.Ignore;
        LexerGlobalOptions.PatternMaxCalls = 200; // lua默认值; 模式匹配是C#递归, 调大会被恶意模式打爆栈

        Cache = new(this);

        Directory.CreateDirectory(modsRootDirectory);
    }

    private SemaphoreSlim GetModLock(ulong workshopId) => _modLocks[workshopId % (ulong)_modLocks.Length];

    public async Task InitializeAsync()
    {
        if (!DstSession.Steam.SteamClient.IsConnected || DstSession.Steam.ContentServers.Count == 0)
        {
            await DstSession.LoginAsync();
            var servers = await DstSession.Steam.GetCdnServersAsync(1);
            var stableServers = await SteamHelper.TestContentServerConnectionAsync(DstSession.Steam.HttpClient, servers, TimeSpan.FromSeconds(3));
            DstSession.Steam.ContentServers = stableServers.ToList();
        }
    }

    public async Task InitializeAsync(Func<DstDownloader, Task> callback)
    {
        await callback.Invoke(DstSession);
    }

    public async Task RunUpdateAllAsync(Action<UpdateProgressArgs>? progress, CancellationToken cancellationToken = default)
    {
        AppDepotKey ??= await DstSession.Steam.GetDepotKeyAsync(DstSession.AppId, DstSession.AppId, cancellationToken);

        await Parallel.ForEachAsync(FastGetAllMods(cancellationToken), new ParallelOptions()
        {
            MaxDegreeOfParallelism = 5,
            CancellationToken = cancellationToken,
        }, async (item, cancellationToken) =>
        {
            var modLock = GetModLock(item.WorkshopId);
            await modLock.WaitAsync(cancellationToken);
            try
            {
                if (item.IsValid is false)
                {
                    progress?.Invoke(new UpdateProgressArgs()
                    {
                        Type = ModsUpdateType.Failed,
                        WorkshopId = item.WorkshopId,
                        Store = null,
                        UpdateElapsed = TimeSpan.Zero,
                    });
                    return;
                }

                bool isExists = false;
                DstModStore? store = null;
                {
                    var modsPath = Path.Combine(ModsRoot, item.WorkshopId.ToString());
                    var storeFilePath = Path.Combine(modsPath, StoreFileName);
                    isExists = File.Exists(storeFilePath);
                }

                store = GetOrVerifyStore(item.WorkshopId, item.UpdatedTime);
                if (isExists && store != null)
                {
                    var isInfoUpdate = await EnsureSteamInfoUpdateAsync(store, item, cancellationToken);
                    if (isInfoUpdate)
                    {
                        InsertCache(store);
                        SaveToFile(store);
                    }
                    progress?.Invoke(new UpdateProgressArgs()
                    {
                        Type = isInfoUpdate ? ModsUpdateType.UpdateInfo : ModsUpdateType.Valid,
                        WorkshopId = item.WorkshopId,
                        Store = store,
                        UpdateElapsed = TimeSpan.Zero,
                    });
                    return;
                }

                Stopwatch sw = Stopwatch.StartNew();
                for (int i = 1; i <= 3; i++)
                {
                    try
                    {
                        store = await DownloadAsync(item, cancellationToken);
                        progress?.Invoke(new UpdateProgressArgs()
                        {
                            Type = isExists ? ModsUpdateType.Update : ModsUpdateType.Download,
                            WorkshopId = item.WorkshopId,
                            Store = store,
                            UpdateElapsed = sw.Elapsed,
                        });
                        InsertCache(store);
                        return;
                    }
                    catch (Exception ex)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (i == 3)
                        {
                            progress?.Invoke(new UpdateProgressArgs()
                            {
                                Type = ModsUpdateType.Failed,
                                WorkshopId = item.WorkshopId,
                                Store = null,
                                UpdateElapsed = sw.Elapsed,
                                Exception = ex,
                            });

                            if (ex is ConnectionException)
                                throw;
                            return;
                        }
                    }
                }
            }
            finally
            {
                modLock.Release();
            }
        });
    }

    public async Task RunUpdateSteamInfoAsync(CancellationToken cancellationToken = default)
    {
        await Parallel.ForEachAsync(FastGetAllMods(cancellationToken), new ParallelOptions()
        {
            MaxDegreeOfParallelism = 5,
            CancellationToken = cancellationToken,
        }, async (item, cancellationToken) =>
        {
            if (item.IsValid is false)
                return;

            var modLock = GetModLock(item.WorkshopId);
            await modLock.WaitAsync(cancellationToken);
            try
            {
                var store = _cache.TryGetValue(item.WorkshopId, out var storeCache) && storeCache.Store != null
                    ? storeCache.Store
                    : GetOrVerifyStore(item.WorkshopId, item.UpdatedTime);

                if (store != null && await EnsureSteamInfoUpdateAsync(store, item, cancellationToken))
                {
                    InsertCache(store);
                    SaveToFile(store);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger?.Invoke($"更新SteamInfo失败 WorkshopId:{item.WorkshopId}", ex);
            }
            finally
            {
                modLock.Release();
            }
        });
    }


    public async Task RunUpdateMultiLanguageDescriptionAsync(CancellationToken cancellationToken = default)
    {
        if (!IsEnableMultiLanguage)
            return;

        // 每种语言单独用cursor顺序查询, 语言之间并行
        await Task.WhenAll(Enum.GetValues<PublishedFileServiceLanguage>().Select(language => Task.Run(async () =>
        {
            await foreach (var item in GetAllMultiLanguageDescription(language, cancellationToken))
            {
                await UpdateMultiLanguageAsync(item.WorkshopId, language, item.Data, cancellationToken);
            }
        }, cancellationToken)));
    }

    private async Task UpdateMultiLanguageAsync(ulong workshopId, PublishedFileServiceLanguage language, DstModStore.MutiLanguage data, CancellationToken cancellationToken)
    {
        var modLock = GetModLock(workshopId);
        await modLock.WaitAsync(cancellationToken);
        try
        {
            var store = _cache.TryGetValue(workshopId, out var cache) && cache.Store != null ? cache.Store : GetOrVerifyStore(workshopId);
            if (store == null)
                return;

            // 内容没变就不重写文件
            if (store.ExtInfo.MultiLanguage?.GetValueOrDefault(language) is { } old && old.Name == data.Name && old.Description == data.Description)
                return;

            store.ExtInfo.MultiLanguage ??= new();
            store.ExtInfo.MultiLanguage[language] = data;
            InsertCache(store);
            SaveToFile(store);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger?.Invoke($"更新多语言描述失败 WorkshopId:{workshopId} Language:{language}", ex);
        }
        finally
        {
            modLock.Release();
        }
    }

    private void InsertCache(DstModStore store)
    {
        var cache = _cache.GetOrAdd(store.WorkshopId, v => new InternalCache());
        cache.Store = store;
    }

    /// <summary>
    /// 确保SteamModInfo更新
    /// </summary>
    /// <param name="store"></param>
    /// <param name="steamModInfo"></param>
    /// <returns>更新了则为true</returns>
    public async Task<bool> EnsureSteamInfoUpdateAsync(DstModStore store, SteamModInfo steamModInfo, CancellationToken cancellationToken = default)
    {
        if (store.SteamModInfo == steamModInfo)
            return false;

        if (store.SteamModInfo is null && steamModInfo != null)
        {
            store.SteamModInfo = steamModInfo;
            return true;
        }
        if (store.SteamModInfo is null || steamModInfo is null)
            return false;

        var info = store.SteamModInfo;
        var other = steamModInfo;

        if (!info.IsValid || !other.IsValid)
            return false;

        bool isUpdate = false;

        if (info.details.Title != other.details.Title)
            isUpdate = true;

        if (info.details.FileDescription != other.details.FileDescription)
            isUpdate = true;

        if (info.details.Favorited != other.details.Favorited)
            isUpdate = true;

        if (info.details.NumCommentsPublic != other.details.NumCommentsPublic)
            isUpdate = true;

        if (info.details.Subscriptions != other.details.Subscriptions)
            isUpdate = true;

        if (info.details.Views != other.details.Views)
            isUpdate = true;

        if (info.details.LifetimeSubscriptions != other.details.LifetimeSubscriptions)
            isUpdate = true;

        if (info.details.LifetimeFavorited != other.details.LifetimeFavorited)
            isUpdate = true;

        bool isPreviewUpdate = false;
        if(info.details.PreviewUrl != other.details.PreviewUrl)
        {
            isUpdate = true;
            isPreviewUpdate = true;
        }
        if(isPreviewUpdate || store.ExtInfo.PreviewImageType is null) // 获取预览图类型
        {
            if (other.details.PreviewUrl is { } url)
            {
                try
                {
                    var imageType = await GetPreviewImageTypeAsync(url, cancellationToken).ConfigureAwait(false);
                    if (store.ExtInfo.PreviewImageType != imageType)
                    {
                        store.ExtInfo.PreviewImageType = imageType;
                        isUpdate = true;
                    }
                }
                catch (Exception)
                {
                    store.ExtInfo.PreviewImageType = null;
                }
            }
        }

        if (other.details.Previews != null)
        {
            if (info.details.Previews?.Length != other.details.Previews.Length)
            {
                isUpdate = true;
            }
        }
        
        if (other.details.VoteData != null)
        {
            if (info.details.VoteData?.Score != other.details.VoteData.Score)
            {
                isUpdate = true;
            }
        }

        if (isUpdate)
        {
            if (info.details.FileDescription == other.details.FileDescription)
                info.details.FileDescription = other.details.FileDescription;
            if (info.details.ShortDescription == other.details.ShortDescription)
                info.details.ShortDescription = other.details.ShortDescription;
            if (info.details.PreviewUrl == other.details.PreviewUrl)
                info.details.PreviewUrl = other.details.PreviewUrl;
            if (info.details.Url == other.details.Url)
                info.details.Url = other.details.Url;
            if (info.details.FileUrl == other.details.FileUrl)
                info.details.FileUrl = other.details.FileUrl;
            if (info.details.Previews != null && other.details.Previews != null)
            {
                if (info.details.Previews.SequenceEqual(other.details.Previews))
                    info.details.Previews = other.details.Previews;
            }
            if (info.details.VoteData != null && other.details.VoteData != null)
            {
                if (info.details.VoteData == other.details.VoteData)
                    info.details.VoteData = other.details.VoteData;
            }
            if (info.details.Tags != null && other.details.Tags != null)
            {
                if (info.details.Tags.SequenceEqual(other.details.Tags))
                    info.details.Tags = other.details.Tags;
            }
            store.SteamModInfo = steamModInfo;
        }

        return isUpdate;
    }


    private async Task<string?> GetPreviewImageTypeAsync(string url, CancellationToken cancellationToken = default)
    {
        try
        {
            return await GetContentTypeAsync(HttpMethod.Head).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // 部分服务器不支持HEAD, 用GET只读响应头
            return await GetContentTypeAsync(HttpMethod.Get).ConfigureAwait(false);
        }

        async Task<string?> GetContentTypeAsync(HttpMethod method)
        {
            using var requestMessage = new HttpRequestMessage(method, url);
            using var response = await DstSession.Steam.HttpClient.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return response.Content.Headers.ContentType?.MediaType;
        }
    }

    public async Task<DstModStore> DownloadAsync(SteamModInfo steamModInfo, CancellationToken cancellationToken = default)
    {
        if (steamModInfo.IsValid is false)
            throw new Exception("无效Mod");

        var dir = Path.Combine(ModsRoot, steamModInfo.WorkshopId.ToString());
        string manifestFilePath = Path.Combine(dir, ManifestFileName);
        string modinfoFilePath = Path.Combine(dir, ModInfoLuaFileName);
        string modmainFilePath = Path.Combine(dir, ModMainLuaFileName);

        DstModStore store = new();

        store.WorkshopId = steamModInfo.WorkshopId;
        store.SteamModInfo = await DstSession.GetModInfoAsync(steamModInfo.WorkshopId, cancellationToken);
        store.UpdatedTime = steamModInfo.UpdatedTime;

        Directory.CreateDirectory(dir);

        if (steamModInfo.IsUGC)
        {
            AppDepotKey ??= await DstSession.Steam.GetDepotKeyAsync(DstSession.AppId, DstSession.AppId);

            var manifest = await DstSession.Steam.GetDepotManifestAsync(DstSession.AppId, DstSession.AppId, steamModInfo.details.HContentFile, "public", cancellationToken);

            // 超过大小上限的文件当作不存在
            var modinfoFileData = manifest.Files!.FirstOrDefault(v => v.FileName == ModInfoLuaFileName && IsLuaFileSizeValid(steamModInfo.WorkshopId, v.FileName, (long)v.TotalSize, MaxModInfoFileSize));
            var modmainFileData = manifest.Files!.FirstOrDefault(v => v.FileName == ModMainLuaFileName && IsLuaFileSizeValid(steamModInfo.WorkshopId, v.FileName, (long)v.TotalSize, MaxModMainFileSize));

            List<DepotManifest.FileData> fileList = new();

            if (modinfoFileData is null || modinfoFileData.TotalSize == 0)
                store.ModInfoLuaSHA1 = "0";
            else
                fileList.Add(modinfoFileData);

            if (modmainFileData is null || modmainFileData.TotalSize == 0)
                store.ModMainLuaSHA1 = "0";
            else
                fileList.Add(modmainFileData);

            bool fileValied = false;
            //下载并验证modinfo.lua和modmain.lua, 重试3次
            for (int i = 0; i < 3; i++)
            {
                await DstSession.Steam.DownloadDepotManifestToDirectoryAsync(dir, DstSession.AppId, AppDepotKey, fileList, cancellationToken);

                if (modinfoFileData != null && modinfoFileData.TotalSize != 0)
                {
                    if (!File.Exists(modinfoFilePath))
                        continue;

                    using var modinfofs = File.OpenRead(modinfoFilePath);
                    if (SHA1.HashData(modinfofs).SequenceEqual(modinfoFileData.FileHash) is false)
                    {
                        continue;
                    }
                    store.ModInfoLuaSHA1 = Convert.ToHexString(modinfoFileData.FileHash);
                }
                if (modmainFileData != null && modmainFileData.TotalSize != 0)
                {
                    if (!File.Exists(modmainFilePath))
                        continue;

                    using var modmainfs = File.OpenRead(modmainFilePath);
                    if (SHA1.HashData(modmainfs).SequenceEqual(modmainFileData.FileHash) is false)
                    {
                        continue;
                    }
                    store.ModMainLuaSHA1 = Convert.ToHexString(modmainFileData.FileHash);
                }

                fileValied = true;
                break;
            }

            if (fileValied is false)
                throw new Exception("文件损坏");

            using MemoryStream ms = new();
            manifest.Serialize(ms);
            ms.Position = 0;

            store.ManifestSHA1 = Convert.ToHexString(SHA1.HashData(ms));
            ms.Position = 0;

            using FileStream fs = new(manifestFilePath, FileMode.Create);
            await ms.CopyToAsync(fs, cancellationToken);
        }
        else
        {
            if (steamModInfo.FileUrl is null)
                throw new Exception("文件URL为空");
            if (steamModInfo.FileSize > (ulong)MaxModFileSize)
                throw new InvalidDataException($"Mod文件大小{steamModInfo.FileSize}超过上限{MaxModFileSize}");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10 + steamModInfo.FileSize / (200.0 * 1024))); // 10s + 200KB/s

            using var response = await DstSession.Steam.HttpClient.GetAsync(FileUrlProxy?.Invoke(steamModInfo.FileUrl) ?? steamModInfo.FileUrl, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            response.EnsureSuccessStatusCode();

            // 小文件放内存, 大文件放临时文件, 避免并发下载大Mod占用大量内存
            await using Stream zipCacheStream = steamModInfo.FileSize <= 16 * 1024 * 1024
                ? new MemoryStream()
                : new FileStream(Path.Combine(dir, $".download.{Guid.NewGuid():N}.tmp"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
            using (var responseStream = await response.Content.ReadAsStreamAsync(timeoutCts.Token))
            {
                await CopyWithLimitAsync(responseStream, zipCacheStream, MaxModFileSize, null, timeoutCts.Token);
            }
            zipCacheStream.Position = 0;

            using ZipArchive zip = new(zipCacheStream, ZipArchiveMode.Read);
            store.ModInfoLuaSHA1 = await ExtractLuaFileAsync(steamModInfo.WorkshopId, zip, ModInfoLuaFileName, modinfoFilePath, MaxModInfoFileSize, cancellationToken);
            store.ModMainLuaSHA1 = await ExtractLuaFileAsync(steamModInfo.WorkshopId, zip, ModMainLuaFileName, modmainFilePath, MaxModMainFileSize, cancellationToken);
        }

        EnsureLuaInfo(store); // 解析失败时ModInfoLua为null, 照样保存store, 下次更新不会再重复解析
        SaveToFile(store);

        return store;
    }

    private bool IsLuaFileSizeValid(ulong workshopId, string fileName, long size, long maxSize)
    {
        if (size <= maxSize)
            return true;
        Logger?.Invoke($"文件超过大小上限, 已跳过 WorkshopId:{workshopId} {fileName} Size:{size}", null);
        return false;
    }

    /// <summary>
    /// 解压zip中的lua文件, 返回SHA1; 不存在或超过大小上限返回"0"
    /// </summary>
    private async Task<string> ExtractLuaFileAsync(ulong workshopId, ZipArchive zip, string fileName, string path, long maxSize, CancellationToken cancellationToken)
    {
        var entry = zip.GetEntry(fileName);
        if (entry is null || !IsLuaFileSizeValid(workshopId, fileName, entry.Length, maxSize))
        {
            File.Delete(path); // 删除旧版本留下的文件
            return "0";
        }

        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        using (var entryStream = entry.Open())
        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            // entry.Length是zip头里声明的大小, 实际解压时同样要限制
            await CopyWithLimitAsync(entryStream, fs, maxSize, sha1, cancellationToken);
        }
        return Convert.ToHexString(sha1.GetHashAndReset());
    }

    private static async Task CopyWithLimitAsync(Stream source, Stream destination, long maxSize, IncrementalHash? hash, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            long total = 0;
            int len;
            while ((len = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                total += len;
                if (total > maxSize)
                    throw new InvalidDataException($"数据超过大小上限{maxSize}");
                hash?.AppendData(buffer, 0, len);
                await destination.WriteAsync(buffer.AsMemory(0, len), cancellationToken);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async IAsyncEnumerable<SteamModInfo> FastGetAllMods([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        HashSet<ulong> cache = new();
        await foreach (var details in QueryAllModsAsync(null, true, cancellationToken))
        {
            SteamModInfo info = new(details);

            if (info.IsValid is false)
                continue;

            if (cache.Add(info.WorkshopId))
                yield return info;
        }
    }

    /// <summary>
    /// 同<see cref="FastGetAllMods"/>, cursor分页只能顺序获取
    /// </summary>
    public IAsyncEnumerable<SteamModInfo> FastParallelGetAllMods(CancellationToken cancellationToken = default) => FastGetAllMods(cancellationToken);

    public async IAsyncEnumerable<(ulong WorkshopId, PublishedFileServiceLanguage Lanauage, DstModStore.MutiLanguage Data)> FastParallelGetAllMultiLanguageDescription([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var language in Enum.GetValues<PublishedFileServiceLanguage>())
        {
            await foreach (var item in GetAllMultiLanguageDescription(language, cancellationToken))
            {
                yield return (item.WorkshopId, language, item.Data);
            }
        }
    }

    private async IAsyncEnumerable<(ulong WorkshopId, DstModStore.MutiLanguage Data)> GetAllMultiLanguageDescription(PublishedFileServiceLanguage language, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var details in QueryAllModsAsync(language, false, cancellationToken))
        {
            SteamModInfo info = new(details);

            if (info.IsValid is false || details.Language != language)
                continue;

            yield return (info.WorkshopId, new DstModStore.MutiLanguage() { Name = info.Name, Description = info.Description });
        }
    }

    /// <summary>
    /// 用cursor遍历所有Mod<br/>
    /// 不用页码分页: 排名变化时页码分页会漏/重复, 并且page有1000页的上限
    /// </summary>
    /// <param name="allDetails">是否返回预览图/标签/投票等完整信息</param>
    private async IAsyncEnumerable<WorkshopFileDetails> QueryAllModsAsync(PublishedFileServiceLanguage? language, bool allDetails, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string cursor = "*";
        while (true)
        {
            QueryFilesResponse? response = null;
            for (int i = 1; i <= 3; i++)
            {
                try
                {
                    response = await DstSession.Steam.PublishedFileService.QueryFiles(
                        cursor: cursor,
                        numperpage: 1000,
                        appid: DstSession.AppId,
                        return_metadata: true,
                        return_previews: allDetails ? true : null,
                        return_kv_tags: allDetails ? true : null,
                        return_vote_data: allDetails ? true : null,
                        return_tags: allDetails ? true : null,
                        language: language,
                        cancellationToken: cancellationToken
                        );
                    break;
                }
                catch (Exception) when (i < 3 && !cancellationToken.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(i), cancellationToken);
                }
            }

            if (response!.PublishedFileDetails is not { Length: > 0 } items)
                yield break;

            foreach (var details in items)
            {
                yield return details;
            }

            if (string.IsNullOrEmpty(response.NextCursor) || response.NextCursor == cursor)
                yield break;
            cursor = response.NextCursor;
        }
    }

    public async Task<WorkshopStorageFileDetails> FastGetModInfoLiteAsync(ulong workshopId)
    {
        return await DstSession.GetModInfoLiteAsync(workshopId);
    }

    public DstModStore? GetOrVerifyStore(ulong workshopId, DateTimeOffset? verifyUpdateTime = null)
    {
        try
        {
            return GetOrVerifyStoreCore(workshopId, verifyUpdateTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // 文件不存在或正在被写入
        }
    }

    // 只读并且允许其他人同时读写/替换, Web和后台可能同时读取同一个Mod
    private static FileStream OpenReadShared(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private DstModStore? GetOrVerifyStoreCore(ulong workshopId, DateTimeOffset? verifyUpdateTime)
    {
        var modsPath = Path.Combine(ModsRoot, workshopId.ToString());
        var storeFilePath = Path.Combine(modsPath, StoreFileName);
        var manifestFilePath = Path.Combine(modsPath, ManifestFileName);
        var modinfoFilePath = Path.Combine(modsPath, ModInfoLuaFileName);
        var modmainFilePath = Path.Combine(modsPath, ModMainLuaFileName);

        if (!Directory.Exists(ModsRoot) || !File.Exists(storeFilePath))
        {
            return null;
        }

        DstModStore? store;
        try
        {
            using FileStream metadataFile = OpenReadShared(storeFilePath);
            store = JsonSerializer.Deserialize<DstModStore>(metadataFile, _dstModStoreJsonOptions)!;
        }
        catch (Exception)
        {
            return null;
        }

        if (store is null)
            return null;

        if (store.ModInfoLuaSHA1 is null || store.ModMainLuaSHA1 is null)
            return null;

        if (store.SteamModInfo is null)
            return null;

        if (verifyUpdateTime != null && store.UpdatedTime != verifyUpdateTime)
            return null;

        // 非UGCMod 验证
        if (store.ManifestSHA1 == null)
        {
            // 如果没有Manifest, 则它不是UGCMod
            if (store.SteamModInfo.IsUGC is true) // UGC Flags不匹配
                return null;

            if (store.ModInfoLuaSHA1 != "0")
            {
                using FileStream modinfoTempFile = OpenReadShared(modinfoFilePath);
                if (!VerifySHA1(modinfoTempFile, store.ModInfoLuaSHA1))
                    return null; // modinfo.lua损坏
            }
            if (store.ModMainLuaSHA1 != "0")
            {
                using FileStream modmainTempFile = OpenReadShared(modmainFilePath);
                if (!VerifySHA1(modmainTempFile, store.ModMainLuaSHA1))
                    return null; // modmain.lua损坏
            }

            if (store.SteamModInfo.FileSize != 0)
            {
                store.ExtInfo.Size = (long)store.SteamModInfo.FileSize;
            }
            return store;
        }
        // UGCMod验证
        else
        {
            if (!File.Exists(manifestFilePath))
                return null;

            {
                using FileStream manifestFile = OpenReadShared(manifestFilePath);
                if (!VerifySHA1(manifestFile, store.ManifestSHA1))
                    return null; //manifest损坏
            }

            var manifest = DepotManifest.LoadFromFile(manifestFilePath)!;

            if (manifest.FilenamesEncrypted)
                return null;

            DepotManifest.FileData? modinfoFileData = null;
            DepotManifest.FileData? modmainFileData = null;

            foreach (var item in manifest.Files!)
            {
                if (item.FileName == ModInfoLuaFileName)
                    modinfoFileData = item;
                else if (item.FileName == ModMainLuaFileName)
                    modmainFileData = item;
            }

            if (store.ModInfoLuaSHA1 != "0" && modinfoFileData != null)
            {
                if (!VerifySHA1(modinfoFileData.FileHash, store.ModInfoLuaSHA1))
                    return null; // manifest modinfo.lua的SHA1不一致

                using FileStream modinfoFile = OpenReadShared(modinfoFilePath);
                if (!VerifySHA1(modinfoFile, store.ModInfoLuaSHA1))
                    return null; // modinfo.lua损坏
            }
            if (store.ModMainLuaSHA1 != "0" && modmainFileData != null)
            {
                if (!VerifySHA1(modmainFileData.FileHash, store.ModMainLuaSHA1))
                    return null; // manifest modmain.lua的SHA1不一致

                using FileStream modmainFile = OpenReadShared(modmainFilePath);
                if (!VerifySHA1(modmainFile, store.ModMainLuaSHA1))
                    return null; // modmain.lua损坏
            }

            if (IsDefaultIncludeManifest)
            {
                store.Manifest = manifest;
            }
            store.ExtInfo.Size = (long)manifest.TotalUncompressedSize;
        }

        // 消除重复的多语言字符串
        if (store.ExtInfo.MultiLanguage is { } multiLanguage)
        {
            multiLanguage.TryGetValue(PublishedFileServiceLanguage.English, out var en);
            multiLanguage.TryGetValue(PublishedFileServiceLanguage.Chinese, out var zh);
            if (en != null)
            {
                if (en.Description == store.SteamModInfo.Description)
                {
                    en.Description = store.SteamModInfo.Description;
                }
            }
            if (en != null && zh != null)
            {
                if (zh.Name == en.Name)
                    zh.Name = en.Name;
                if (zh.Description == en.Description)
                    zh.Description = en.Description;
            }
        }

        return store;
    }
    private static bool VerifySHA1(Stream stream, string hexSHA1)
    {
        if(hexSHA1.Length != 40)
            return false;
        Span<byte> streamSHA1 = stackalloc byte[20];
        SHA1.HashData(stream, streamSHA1);
        Span<byte> hexSHA1Bytes = stackalloc byte[20];
        Convert.FromHexString(hexSHA1, hexSHA1Bytes, out _, out _);
        return streamSHA1.SequenceEqual(hexSHA1Bytes);
    }
    private static bool VerifySHA1(byte[] bytesSHA1, string hexSHA1)
    {
        if (hexSHA1.Length != 40)
            return false;
        if(bytesSHA1.Length != 20)
            return false;
        Span<byte> hexSHA1Bytes = stackalloc byte[20];
        Convert.FromHexString(hexSHA1, hexSHA1Bytes, out _, out _);
        return hexSHA1Bytes.SequenceEqual(bytesSHA1);
    }

    public async Task<DstModStore?> GetOrDownloadAsync(ulong workshopId, CancellationToken cancellationToken = default)
    {
        if (TryGetFreshCache(workshopId, out var cachedStore))
            return cachedStore;
        if (_notFoundCache.TryGetValue(workshopId, out var notFoundTime) && DateTimeOffset.Now - notFoundTime < NotFoundCacheExpiration)
            return null;

        var modLock = GetModLock(workshopId);
        await modLock.WaitAsync(cancellationToken);
        try
        {
            if (TryGetFreshCache(workshopId, out cachedStore)) // 等锁期间可能已被其他请求更新
                return cachedStore;

            //在线获取
            var liteInfo = await DstSession.GetModInfoLiteAsync(workshopId, cancellationToken);
            if (liteInfo.Result != 1)
            {
                //如果获取失败, 则使用本地缓存
                var localStore = GetOrVerifyStore(workshopId);
                return localStore is null ? AddNotFound(workshopId) : UpdateCache(localStore);
            }

            var store = GetOrVerifyStore(workshopId, liteInfo.TimeUpdated);
            if (store is { })
                return UpdateCache(store);

            var tempInfo = await DstSession.GetModInfoAsync(workshopId, cancellationToken).ConfigureAwait(false);
            if (tempInfo.IsValid is false)
                return AddNotFound(workshopId);

            var result = await DownloadAsync(tempInfo, cancellationToken).ConfigureAwait(false);
            return UpdateCache(result);
        }
        finally
        {
            modLock.Release();
        }
    }

    private bool TryGetFreshCache(ulong workshopId, out DstModStore? store)
    {
        store = null;
        if (!_cache.TryGetValue(workshopId, out var cache) || cache.Store is null || DateTimeOffset.Now - cache.UpdateDateTime >= CacheExpiration)
            return false;
        store = cache.Store;
        return true;
    }

    private DstModStore UpdateCache(DstModStore store)
    {
        _cache[store.WorkshopId] = new InternalCache() { Store = store, UpdateDateTime = DateTimeOffset.Now };
        _notFoundCache.TryRemove(store.WorkshopId, out _);
        return store;
    }

    private DstModStore? AddNotFound(ulong workshopId)
    {
        if (_notFoundCache.Count >= 100_000) // 简单限制大小
            _notFoundCache.Clear();
        _notFoundCache[workshopId] = DateTimeOffset.Now;
        return null;
    }

    public void EnsureCache()
    {
        foreach (var store in GetAllStores())
        {
            _cache[store.WorkshopId] = new InternalCache() { UpdateDateTime = DateTimeOffset.Now, Store = store };
        }
    }

    public IEnumerable<DstModStore> GetAllStores()
    {
        var oldStringCacheMaxCount = LuaObjectJsonConverter.StringCacheMaxCount;
        var oldStringCacheMaxCharsLength = LuaObjectJsonConverter.StringCacheMaxCharsLength;
        var oldNumberCacheMaxCount = LuaObjectJsonConverter.NumberCacheMaxCount;
        LuaObjectJsonConverter.StringCacheMaxCount = 10000;
        LuaObjectJsonConverter.StringCacheMaxCharsLength = 200;
        LuaObjectJsonConverter.NumberCacheMaxCount = 10000;

        HashSet<string> tagsCache = new();

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(ModsRoot))
            {
                if (!ulong.TryParse(Path.GetFileName(dir), out var id))
                    continue;

                var info = GetOrVerifyStore(id, null);

                if (info == null)
                    continue;

                // tags string intern
                foreach (ref var item in (info.SteamModInfo?.details.Tags ?? []).AsSpan())
                {
                    if (tagsCache.TryGetValue(item.Tag, out var tag))
                    {
                        item.Tag = tag;
                    }
                    else
                    {
                        tagsCache.Add(item.Tag);
                    }
                    if (item.DisplayName is { })
                    {
                        if (tagsCache.TryGetValue(item.DisplayName, out var displayName))
                        {
                            item.DisplayName = displayName;
                        }
                        else
                        {
                            tagsCache.Add(item.DisplayName);
                        }
                    }
                }
                foreach (ref var tag in (info.SteamModInfo?.Tags ?? []).AsSpan())
                {
                    if (tagsCache.TryGetValue(tag, out var value))
                    {
                        tag = value;
                    }
                    else
                    {
                        tagsCache.Add(tag);
                    }
                }

                yield return info;
            }
        }
        finally // 枚举提前结束或异常时也要恢复静态设置
        {
            LuaObjectJsonConverter.StringCache.Clear();
            LuaObjectJsonConverter.NumberCache.Clear();
            LuaObjectJsonConverter.StringCacheMaxCount = oldStringCacheMaxCount;
            LuaObjectJsonConverter.StringCacheMaxCharsLength = oldStringCacheMaxCharsLength;
            LuaObjectJsonConverter.NumberCacheMaxCount = oldNumberCacheMaxCount;
        }
    }

    public bool EnsureLuaInfo(DstModStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(store.SteamModInfo);

        if (store.ModInfoLuaSHA1 is "0")
            return false;

        var file = new FileInfo(Path.Combine(ModsRoot, store.SteamModInfo.WorkshopId.ToString(), ModInfoLuaFileName));
        if (!file.Exists)
            return false;
        if (!IsLuaFileSizeValid(store.SteamModInfo.WorkshopId, file.Name, file.Length, MaxModInfoFileSize))
            return false;

        var code = File.ReadAllText(file.FullName, System.Text.Encoding.UTF8);
        var info = GetLuaInfo(code.AsMemory(), store.SteamModInfo.WorkshopId);
        if (info is null)
            return false;

        store.ModInfoLua = info;
        return true;
    }

    /// <summary>
    /// 在沙箱中执行modinfo.lua并读取信息, 失败(语法错误/超出执行限制等)返回null<br/>
    /// 线程安全, 每次调用使用独立的Script
    /// </summary>
    public ModInfoLua? GetLuaInfo(ReadOnlyMemory<char> luaCode, ulong id)
    {
        if (luaCode.Length == 0)
            return null;

        try
        {
            var env = LuaSandbox.Execute(luaCode, globals => globals["folder_name"] = $"workshop-{id}");

            var description = env["description"];
            var configuration_options = env["configuration_options"] as Table;

            return new ModInfoLua()
            {
                Author = ToLuaString(env["author"])!, // modinfo可能没有author/name
                Name = ToLuaString(env["name"])!,
                Description = description switch
                {
                    string str => str,
                    Table _table => "",
                    _ => description?.ToString()
                },
                Version = env["version"]?.ToString(),
                ApiVersion = ToInt(env["api_version"]),
                ApiVersionDst = ToInt(env["api_version_dst"]),
                ClientOnlyMod = env["client_only_mod"] as bool?,
                ServerOnlyMod = env["server_only_mod"] as bool?,
                ConfigurationOptions = configuration_options is null ? null : ParseOptions(configuration_options),
            };
        }
        catch (Exception e)
        {
            Logger?.Invoke($"解析modinfo.lua失败 WorkshopId:{id}", e);
            return null;
        }

        static string? ToLuaString(object? value) => value switch
        {
            string str => str,
            double number => number.ToString(),
            _ => null,
        };

        static int? ToInt(object? value) => value switch
        {
            double number when double.IsFinite(number) => (int)number,
            string str when int.TryParse(str, out var number) => number,
            _ => null,
        };
    }

    public DstConfigurationOption[] ParseOptions(Table table)
    {
        // 共享的options表可以被大量引用, 限制总数量防止结果膨胀
        int budget = 50_000;

        List<DstConfigurationOption> config_options = new(table.Length);
        foreach (var obj in table.Values)
        {
            var table_item = obj.Table;
            if (table_item is null)
                continue;

            if (--budget < 0)
                throw new InvalidDataException("configuration_options数量过多");

            DstConfigurationOption item = new();

            var name = ToString(table_item["name"]);
            var label = ToString(table_item["label"]);
            var default_value = table_item["default"];
            var options = table_item["options"] as Table;
            var hover = table_item["hover"];

            item.Name = name;
            item.Label = label;
            item.Default = LuaConverter.ToClrObject(default_value);
            item.Hover = ToString(hover);

            if (options != null)
            {
                List<DstConfigurationOptionItem> list = new(options.Length);
                foreach (var table_option in options.Values)
                {
                    if (table_option is null || table_option.IsNil())
                        continue;

                    if (table_option.Table is null)
                        continue;

                    if (--budget < 0)
                        throw new InvalidDataException("configuration_options数量过多");

                    DstConfigurationOptionItem option = new();
                    option.Description = ToString(table_option.Table!["description"])!;
                    var data = table_option.Table!["data"];
                    option.Data = LuaConverter.ToClrObject(data);
                    option.Hover = ToString(table_option.Table!["hover"]);

                    list.Add(option);
                }
                item.Options = list.ToArray();
            }

            config_options.Add(item);
        }
        return config_options.ToArray();

        static string? ToString(object obj)
        {
            return obj switch
            {
                string str => str,
                Table _table => "",
                double _double => _double.ToString(),
                bool _bool => _bool.ToString(),
                null => null,
                _ => ""
            };
        }
    }

    public void SaveToFile(DstModStore store)
    {
        ArgumentNullException.ThrowIfNull(store);

        var path = Path.Combine(ModsRoot, store.SteamModInfo!.WorkshopId.ToString(), StoreFileName);
        // 先写临时文件再替换, 写入中途崩溃不会留下截断的json
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (FileStream fs = new(tempPath, FileMode.CreateNew))
            {
                JsonSerializer.Serialize(fs, store, JsonOptions);
                fs.Flush(flushToDisk: true);
            }
            for (int i = 1; ; i++)
            {
                try
                {
                    File.Move(tempPath, path, overwrite: true);
                    break;
                }
                catch (Exception ex) when (i < 5 && ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(20 * i); // Windows上目标文件正被读取时无法替换, 稍后重试
                }
            }
        }
        catch
        {
            File.Delete(tempPath);
            throw;
        }
    }

    public async Task<bool> IncludeManifest(DstModStore store)
    {
        if (store.SteamModInfo is null)
            return false;

        if (store.ManifestSHA1 is null)
            return false;

        var manifestFilePath = Path.Combine(ModsRoot, store.SteamModInfo.WorkshopId.ToString(), ManifestFileName);
        var bytes = await File.ReadAllBytesAsync(manifestFilePath);
        if (SHA1.HashData(bytes).AsSpan().SequenceEqual(Convert.FromHexString(store.ManifestSHA1)) is false)
            return false; //manifest损坏

        var manifest = DepotManifest.Deserialize(bytes);

        if (manifest.FilenamesEncrypted)
            return false;

        store.Manifest = manifest;
        return true;
    }

    public void Dispose()
    {
        _cache.Clear();
        DstSession.Dispose();
    }

    private class InternalCache
    {
        public DstModStore? Store { get; set; }
        public DateTimeOffset UpdateDateTime { get; set; }
    }


    public enum ModsUpdateType
    {
        /// <summary>
        /// 已存在, 并且最新
        /// </summary>
        Valid,
        /// <summary>
        /// 需要更新
        /// </summary>
        Update,
        /// <summary>
        /// 不存在, 需要下载
        /// </summary>
        Download,
        /// <summary>
        /// 下载失败
        /// </summary>
        Failed,
        /// <summary>
        /// 更新Steam信息(订阅数量, 详细信息等)
        /// </summary>
        UpdateInfo,
    }

    public class UpdateProgressArgs
    {
        public ModsUpdateType Type { get; set; }
        public ulong WorkshopId { get; set; }
        public DstModStore? Store { get; set; }
        public TimeSpan UpdateElapsed { get; set; }
        public Exception? Exception { get; set; }
    }

    public class StoresCache(DstModsFileService service) : IReadOnlyCollection<DstModStore?>
    {
        public DstModStore? this[ulong workshopId]
        {
            get => service._cache[workshopId].Store;
        }

        public int Count => service._cache.Count;

        public IEnumerable<ulong> Keys => service._cache.Select(v => v.Key);

        public IEnumerable<DstModStore?> Values => service._cache.Select(v => v.Value.Store);

        public bool ContainsKey(ulong key) => service._cache.ContainsKey(key);

        public bool TryGetValue(ulong key, out DstModStore? value)
        {
            var isOk = service._cache.TryGetValue(key, out var temp);
            value = temp?.Store;
            return isOk;
        }

        public IEnumerator<DstModStore?> GetEnumerator() => service._cache.Values.Select(v => v.Store).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}


//public class ObjectCacheJsonConverter : JsonConverter<object>
//{
//    public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
//    {
//        if (reader.TokenType is JsonTokenType.StartObject)
//        {
//            throw new Exception("不支持Object读取");
//        }
//        return null;
//    }

//    public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options)
//    {
//        JsonSerializer.Serialize(value);
//    }
//}