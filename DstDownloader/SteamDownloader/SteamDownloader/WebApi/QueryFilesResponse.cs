using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace SteamDownloader.WebApi;

public class QueryFilesResponse
{
    [JsonPropertyName("total")]
    public uint Total { get; set; }

    /// <summary>
    /// 使用cursor分页时, 下一页的cursor
    /// </summary>
    [JsonPropertyName("next_cursor")]
    public string? NextCursor { get; set; }

    [JsonPropertyName("publishedfiledetails")]
    public WorkshopFileDetails[]? PublishedFileDetails { get; set; }
}
