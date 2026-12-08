using System.Text.Json.Serialization;

namespace DstServerQuery.Models.Lobby.Interfaces.V2;

/// <summary>
/// 详情接口返回的服务器信息: 比列表多了世界设置 (列表里两万多个服务器不带它, 省流量和内存)
/// </summary>
public interface ILobbyServerDetailsV2 : ILobbyServerDetailedV2
{
    [JsonPropertyName("WorldGen")]
    public LobbyWorldGen[]? WorldGen { get; set; } //世界设置, 每个世界 (地上, 洞穴) 一项
}
