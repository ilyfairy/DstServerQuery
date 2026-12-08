using DstDownloaders.Mods;
using DstServerQuery.Web.Helpers;
using DstServerQuery.Web.Models.Configurations;

namespace DstServerQuery.Web.Services;

public class DstModsFileHosedService(IServiceProvider serviceProvider) : BackgroundService
{
    private readonly ILogger<DstModsFileService> _logger = serviceProvider.GetRequiredService<ILogger<DstModsFileService>>();
    private readonly DstModsFileServiceOptions _options = serviceProvider.GetRequiredService<DstModsFileServiceOptions>();
    private readonly DstModsFileService _service = serviceProvider.GetRequiredService<DstModsFileService>();

    /// <summary>
    /// 更新所有Mods时, 超过这个时间没有任何进度就认为卡住了, 取消本轮更新
    /// </summary>
    private static readonly TimeSpan UpdateStallTimeout = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield(); // 加载缓存是同步的, 不要阻塞宿主启动

        _service.StringCacheConverter = new();
        _service.IsEnableMultiLanguage = _options.IsEnableMultiLanguage;
        _service.Logger = (msg, ex) => _logger.LogWarning(ex, "{Msg}", msg);

        // 饥荒Mods服务
        _logger.LogInformation("DstModsFileService Root: {Root}", _options.RootPath);
        _logger.LogInformation("DstModsFileService FileProxyUrl: {Url}", _options.FileUrlProxy);

        // 先加载本地已下载的Mods, 它不需要登录Steam. 以前放在登录之后, 登录失败时一个都不会加载, 只能查到按需下载的少量Mods
        _service.EnsureCache();
        _logger.LogInformation("DstModsFileService 一共加载了{Count}个Mods", _service.Cache.Count);

        await LoginAsync(stoppingToken);

        if (_service.Cache.Count != 0)
        {
            try
            {
                _logger.LogInformation("DstModsFileService 开始更新所有Mods的SteamInfo");
                await _service.RunUpdateSteamInfoAsync(stoppingToken);
                _logger.LogInformation("DstModsFileService 更新所有Mods的SteamInfo成功");
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "DstModsFileService 更新所有Mods的SteamInfo失败");
            }
        }

        var lastStringCacheClear = DateTimeOffset.Now;
        while (!stoppingToken.IsCancellationRequested)
        {
            if (_service.Cache.Count != 0)
            {
                try
                {
                    _logger.LogInformation("DstModsFileService 开始更新多语言描述");
                    await _service.RunUpdateMultiLanguageDescriptionAsync(stoppingToken);
                    _logger.LogInformation("DstModsFileService 多语言描述更新完成");
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogError(ex, "DstModsFileService 多语言描述更新异常");
                }
            }

            await UpdateAllAsync(stoppingToken);

            if (DateTimeOffset.Now - lastStringCacheClear > TimeSpan.FromDays(7))
            {
                _service.StringCacheConverter.Cache.Clear(); // 每7天清理字符串缓存
                lastStringCacheClear = DateTimeOffset.Now;
            }

            await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
        }
    }

    /// <summary>
    /// 登录Steam, 失败时退避重试 (30秒起, 最长1小时)
    /// </summary>
    private async Task LoginAsync(CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await _service.InitializeAsync(async dst =>
                {
                    await dst.LoginAsync(cancellationToken);
                    await Helper.EnsureContentServerAsync(dst, cancellationToken);
                });
                _logger.LogInformation("DstModsFileService 登录成功");
                return;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                var delay = TimeSpan.FromSeconds(Math.Min(30 * Math.Pow(2, attempt - 1), 3600));
                _logger.LogError(ex, "DstModsFileService 登录失败, {Delay}后重试 (第{Attempt}次)", delay, attempt);
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    private async Task UpdateAllAsync(CancellationToken stoppingToken)
    {
        try
        {
            _logger.LogInformation("DstModsFileService 开始更新所有Mods");

            // 看门狗: 每有进度就重新计时, 超时没有进度时取消本轮
            using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            stallCts.CancelAfter(UpdateStallTimeout);

            await _service.RunUpdateAllAsync(v =>
            {
                stallCts.CancelAfter(UpdateStallTimeout);

                //log
                if (v.Type is DstModsFileService.ModsUpdateType.Valid or DstModsFileService.ModsUpdateType.UpdateInfo)
                    return;

                if (v.Type is DstModsFileService.ModsUpdateType.Failed)
                {
                    _logger.LogWarning("DstModsFileService  下载Mod失败  {WorkshopId,-10}  用时:{Time:0.000}s  {Name}  {Exception}"
                        , v.WorkshopId, v.UpdateElapsed.TotalMilliseconds / 1000.0, v.Store?.SteamModInfo?.Name, v.Exception?.Message);
                }
                else
                {
                    var typeString = v.Type switch
                    {
                        DstModsFileService.ModsUpdateType.Update => "更新Mod成功",
                        DstModsFileService.ModsUpdateType.Download => "下载Mod成功",
                        _ => string.Empty,
                    };
                    _logger.LogInformation("DstModsFileService  {Type}  {WorkshopId,-10}  用时:{Time:0.000}s  {Name}"
                        , typeString, v.WorkshopId, v.UpdateElapsed.TotalMilliseconds / 1000.0, v.Store?.SteamModInfo?.Name);
                }
            }, stallCts.Token);
            _logger.LogInformation("DstModsFileService 所有Mods更新完成, 共{Count}个", _service.Cache.Count);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogError("DstModsFileService 更新Mods超过{Timeout}没有进度, 已取消本轮更新", UpdateStallTimeout);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "DstModsFileService 更新Mods异常");
        }
    }
}
