using DstServerQuery.EntityFrameworkCore.Model;
using DstServerQuery.EntityFrameworkCore.Model.Entities;
using Microsoft.EntityFrameworkCore;

namespace DstServerQuery.Web.Services;

/// <summary>
/// 每小时清理一次过期的历史记录<br/>
/// 需要在 <see cref="AppHostedService"/> 之后注册: 宿主按注册顺序启动服务, 这样开始清理时数据库已经迁移完成
/// </summary>
public class HistoryCleanupService(IServiceProvider serviceProvider, TimeSpan expiration) : BackgroundService
{
    private const int BatchSize = 10000;
    private readonly ILogger<HistoryCleanupService> _logger = serviceProvider.GetRequiredService<ILogger<HistoryCleanupService>>();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("HistoryCleanupService 历史记录清理过期时间: {Expiration}天", expiration.TotalDays);

        // PeriodicTimer 不会重入: 一次清理超过1小时, 下一次会在它结束后才开始
        using PeriodicTimer timer = new(TimeSpan.FromHours(1));
        do
        {
            try
            {
                await CleanupAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "HistoryCleanupService 清理异常");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task CleanupAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("HistoryCleanupService 准备清理历史记录");

        using var scope = serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DstDbContext>();
        if (db.Database.IsInMemory()) // 内存数据库不支持ExecuteDelete
            return;

        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));

        var e = DateTimeOffset.UtcNow - expiration;

        while (true)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

            var historyServerItem = await db.ServerHistoryItems
                .Where(v => v.DateTime < e)
                .OrderBy(v => v.Id)
                .Take(BatchSize)
                .Select(v => new DstServerHistoryItem()
                {
                    Id = v.Id,
                    DaysInfoId = v.DaysInfoId
                })
                .ToArrayAsync(cancellationToken);

            if (historyServerItem is [])
            {
                await transaction.CommitAsync(cancellationToken);
                break;
            }

            var historyServerItemIds = historyServerItem.Select(v => v.Id).ToList();

            await db.HistoryServerItemPlayerPair
                .Where(v => historyServerItemIds.Contains(v.HistoryServerItemId))
                .ExecuteDeleteAsync(cancellationToken);

            // ServerHistoryItems 引用 DaysInfos, 必须先删 ServerHistoryItems 再删 DaysInfos
            await db.ServerHistoryItems
                .Where(v => historyServerItemIds.Contains(v.Id))
                .ExecuteDeleteAsync(cancellationToken);

            var daysInfoIdsToDelete = historyServerItem
                .Where(v => v.DaysInfoId.HasValue)
                .Select(v => v.DaysInfoId!.Value)
                .ToList();

            if (daysInfoIdsToDelete.Count > 0)
            {
                await db.DaysInfos
                    .Where(d => daysInfoIdsToDelete.Contains(d.Id))
                    .ExecuteDeleteAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken); // 未提交时 Dispose 会回滚
            _logger.LogInformation("HistoryCleanupService 清理历史记录数量 {Count}", historyServerItem.Length);
        }

        var countInfos = await DeleteInBatchesAsync(
            () => db.ServerHistoryCountInfos.Where(v => v.UpdateDate < e).OrderBy(v => v.Id).Select(v => v.Id).Take(BatchSize).ToListAsync(cancellationToken),
            ids => db.ServerHistoryCountInfos.Where(v => ids.Contains(v.Id)).ExecuteDeleteAsync(cancellationToken));

        // 没有历史记录引用 (上面已经删掉了过期的记录) 并且长时间没更新的服务器
        var servers = await DeleteInBatchesAsync(
            () => db.ServerHistories.Where(v => v.UpdateTime < e && !db.ServerHistoryItems.Any(i => i.ServerId == v.Id))
                .OrderBy(v => v.Id).Select(v => v.Id).Take(BatchSize).ToListAsync(cancellationToken),
            ids => db.ServerHistories.Where(v => ids.Contains(v.Id)).ExecuteDeleteAsync(cancellationToken));

        // 玩家没有更新时间, 没有任何历史记录引用就说明过期时间内没出现过
        var players = await DeleteInBatchesAsync(
            () => db.Players.Where(v => !db.HistoryServerItemPlayerPair.Any(p => p.PlayerId == v.Id))
                .OrderBy(v => v.Id).Select(v => v.Id).Take(BatchSize).ToListAsync(cancellationToken),
            ids => db.Players.Where(v => ids.Contains(v.Id)).ExecuteDeleteAsync(cancellationToken));

        _logger.LogInformation("HistoryCleanupService 清理完成 数量统计:{CountInfos} 服务器:{Servers} 玩家:{Players}", countInfos, servers, players);
    }

    /// <summary>
    /// 分批删除, 避免一次删除太多行锁表/事务过大
    /// </summary>
    private static async Task<int> DeleteInBatchesAsync<TKey>(Func<Task<List<TKey>>> nextBatch, Func<List<TKey>, Task<int>> delete)
    {
        int count = 0;
        while (await nextBatch() is { Count: > 0 } ids)
        {
            int deleted = await delete(ids);
            if (deleted == 0)
                break;
            count += deleted;
        }
        return count;
    }
}

public static class HistoryCleanupServiceExtensions
{
    public static IServiceCollection AddHistoryCleanupService(this IServiceCollection serviceDescriptors, int? expirationHours)
    {
        if (expirationHours is null or < 0) return serviceDescriptors;
        serviceDescriptors.AddHostedService(v => new HistoryCleanupService(v, TimeSpan.FromHours(expirationHours.Value)));
        return serviceDescriptors;
    }
}
