namespace DstServerQuery.Models.Lobby;

/// <summary>
/// 一个世界 (地上或洞穴) 的世界生成和世界设置, 从大厅详情的 worldgen 字段解析
/// </summary>
public class LobbyWorldGen
{
    /// <summary>
    /// forest 或 cave
    /// </summary>
    public string? Location { get; init; }

    /// <summary>
    /// 世界预设Id, 例如 SURVIVAL_TOGETHER, DST_CAVE
    /// </summary>
    public string? Id { get; init; }

    /// <summary>
    /// 世界设置预设
    /// </summary>
    public string? SettingsId { get; init; }
    public string? SettingsName { get; init; }
    public string? SettingsDesc { get; init; }

    /// <summary>
    /// 世界生成预设
    /// </summary>
    public string? WorldgenId { get; init; }
    public string? WorldgenName { get; init; }
    public string? WorldgenDesc { get; init; }

    /// <summary>
    /// 游戏风格, 例如 survival, relaxed
    /// </summary>
    public string? Playstyle { get; init; }

    /// <summary>
    /// 自定义选项 key → value, 例如 spiders → often
    /// </summary>
    public Dictionary<string, string> Overrides { get; init; } = [];
}
