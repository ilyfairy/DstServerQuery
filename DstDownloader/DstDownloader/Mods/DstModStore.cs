using SteamKit2;
using System.Text.Json.Serialization;
using SteamDownloader.Helpers.JsonConverters;
using SteamDownloader.WebApi.Interfaces;

namespace DstDownloaders.Mods;

public class DstModStore
{
    public SteamModInfo? SteamModInfo { get; set; }

    /// <summary>
    /// 为null时, 则是非 UGC Mod
    /// </summary>
    public string? ManifestSHA1 { get; set; }

    [JsonConverter(typeof(DateTimeOffsetSecondConverter))]
    public DateTimeOffset? UpdatedTime { get; set; }

    public ModInfoLua? ModInfoLua { get; set; }

    /// <summary>
    /// 客户端模组还是服务器模组. 以modinfo.lua的client_only_mod为准,
    /// 没有解析过的 (旧缓存, 解析失败, 没有modinfo.lua) 看创意工坊标签, 上传时会按modinfo.lua自动加client_only_mod标签
    /// </summary>
    [JsonIgnore]
    public DstModType ModType => (ModInfoLua?.ClientOnlyMod ?? SteamModInfo?.Tags?.Contains("client_only_mod")) is true
        ? DstModType.Client
        : DstModType.Server;

    public string? ModInfoLuaSHA1 { get; set; } // null时无效, "0"时没有modinfo.lua
    public string? ModMainLuaSHA1 { get; set; } // null时无效, "0"时没有modmain.lua
    public ulong WorkshopId { get; set; }

    public DepotManifest? Manifest;

    public ExtendedInfo ExtInfo { get; set; } = new();

    //public (string Description, bool IsMarkup) GetDescripion()
    //{
    //    if (!string.IsNullOrEmpty(SteamModInfo?.Description))
    //    {
    //        return (SteamModInfo.Description, true);
    //    }
    //    else if(!string.IsNullOrEmpty(ModInfoLua?.Description))
    //    {
    //        return (ModInfoLua.Description, false);
    //    }
    //    return (string.Empty, false);
    //}

    public class ExtendedInfo
    {
        /// <summary>
        /// Mods下载后的大小
        /// </summary>
        public long Size { get; set; }

        /// <summary>
        /// 预览图的类型
        /// </summary>
        public string? PreviewImageType { get; set; }

        public Dictionary<PublishedFileServiceLanguage, MutiLanguage>? MultiLanguage { get; set; }
    }

    public class MutiLanguage
    {
        public string? Name { get; set; }
        public string? Description { get; set; }
    }
}
