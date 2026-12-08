using DstDownloaders;
using DstDownloaders.Mods;
using DstServerQuery.EntityFrameworkCore;
using DstServerQuery.EntityFrameworkCore.Model;
using DstServerQuery.Helpers;
using DstServerQuery.Models.Requests;
using DstServerQuery.Services;
using DstServerQuery.Web.Helpers;
using DstServerQuery.Web.Models.Configurations;
using Microsoft.EntityFrameworkCore;

namespace DstServerQuery.Web.Services;

public class AppHostedService(ILogger<AppHostedService> _logger,
                              IServiceProvider _serviceProvider,
                              IConfiguration _configuration,
                              DstWebConfig _dstWebConfig,
                              SteamOptions _steamOptions,
                              DstVersionService _dstVersionService,
                              DstVersionServiceOptions _dstVersionServiceOptions,
                              DstModsFileServiceOptions _dstModsFileServiceOptions,
                              HistoryCountService _historyCountService,
                              LobbyServerManager _lobbyServerManager,
                              GeoIPService _geoIPService) : IHostedService
{
    private DstModsFileService? _dstModsFileService;
    private Task? _dstVersionServiceTask;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _dstModsFileService = _serviceProvider.GetService<DstModsFileService>();

        using var scope = _serviceProvider.CreateScope();
        _logger.LogInformation("IHostApplicationBuilder Start");

        SimpleCacheDatabase simpleCacheDatabase = scope.ServiceProvider.GetRequiredService<SimpleCacheDatabase>();

        // 键值对缓存数据库
        simpleCacheDatabase.EnsureInitialize();

        // 数据库迁移
        using var dbContext = scope.ServiceProvider.GetRequiredService<DstDbContext>();
        bool isMigration = false;
        try
        {
            isMigration = dbContext.Database.GetPendingMigrations().Any();
        }
        catch { }
        if (isMigration)
        {
            dbContext.Database.SetCommandTimeout(TimeSpan.FromMinutes(100));
            await dbContext.Database.MigrateAsync(cancellationToken); //执行迁移
            _logger.LogInformation("数据库迁移成功");
        }
        else
        {
            await dbContext.Database.EnsureCreatedAsync(cancellationToken);
            _logger.LogInformation("数据库创建成功");
        }

        try
        {
            await _historyCountService.Initialize();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "HistoryCountManager初始化失败");
        }


        // 配置GeoIP, 失败时继续启动, 只是服务器没有国家信息
        if (_configuration.GetValue<string>("GeoLite2Path") is string geoLite2Path)
        {
            try
            {
                _geoIPService.Initialize(Path.Combine(AppContext.BaseDirectory, geoLite2Path)); // 相对路径相对于程序目录
                DstConverterHelper.GeoIPService = _geoIPService;
                _logger.LogInformation("GeoIP初始化成功");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "GeoIP初始化异常, 服务器将没有国家信息");
            }
        }

        // 启动服务管理器
        await _lobbyServerManager.Start();
        _logger?.LogInformation("启动LobbyServerManager");

        try
        {
            if (_dstVersionServiceOptions.IsEnabled)
            {
                // 饥荒版本获取服务
                _dstVersionService.DstDownloaderFactory = () =>
                {
                    return new DstDownloader(Helper.CreateSteamSession(_serviceProvider))
                    {
                        IsCache = false,
                    };
                };
                var defaultVersion = simpleCacheDatabase.Get<long?>("DstVersion") ?? _dstVersionServiceOptions.DefaultVersion;
                _dstVersionService.VersionUpdated += (sender, version) =>
                {
                    using var scope = _serviceProvider.CreateScope();
                    using var simpleCacheDatabase = scope.ServiceProvider.GetRequiredService<SimpleCacheDatabase>();
                    simpleCacheDatabase["DstVersion"] = version;
                };
                _dstVersionServiceTask = _dstVersionService.RunAsync(defaultVersion, _dstVersionServiceOptions.IsDisabledUpdate);
                _ = _dstVersionServiceTask.ContinueWith(task =>
                {
                    _logger!.LogError(task.Exception, "饥荒版本服务异常退出");
                }, TaskContinuationOptions.OnlyOnFaulted);
            }
            else
            {
                _logger!.LogInformation("饥荒版本服务未启用");
            }
        }
        catch (Exception ex)
        {
            _logger!.LogError(ex, "饥荒版本服务启动失败");
        }

    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("IHostApplicationBuilder Shutdowning");

        _dstVersionService.Dispose();
        if (_dstVersionServiceTask is not null)
        {
            try
            {
                await _dstVersionServiceTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("等待饥荒版本服务停止超时");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "饥荒版本服务停止异常");
            }
        }
        _lobbyServerManager.Dispose();
        _dstModsFileService?.Dispose();
    }
}
