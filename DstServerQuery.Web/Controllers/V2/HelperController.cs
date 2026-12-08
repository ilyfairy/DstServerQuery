using Asp.Versioning;
using DstServerQuery.EntityFrameworkCore.Model;
using DstServerQuery.Web.Helpers;
using DstServerQuery.Web.Models.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DstServerQuery.Web.Controllers.V2;

[ApiController]
[ApiVersion(2.0)]
[Route("api/v{version:apiVersion}/[controller]")]
[Produces("application/json")]
public class HelperController(
    ILogger<HelperController> _logger,
    DstDbContext _dbContext
    ) : ControllerBase
{
    /// <summary>
    /// 根据标签获取颜色
    /// </summary>
    /// <param name="tags"></param>
    /// <returns></returns>
    [HttpPost("GetTagsColor")]
    [Produces("application/json")]
    [ProducesResponseType<ColorResponse>(200)]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> GetTagsColor([FromBody] string[] tags)
    {
        var colors = await _dbContext.TagColors.Where(v => tags.Contains(v.Name)).ToArrayAsync();

        Dictionary<string, string> colorDictionary = [];
        foreach (var color in colors)
        {
            colorDictionary.TryAdd(color.Name, color.Color);
        }

        foreach (var item in tags)
        {
            colorDictionary.TryAdd(item, Helper.GetRandomColor(50, 180)); // tags可能重复
        }

        ColorResponse response = new()
        {
            Colors = colorDictionary
        };
        return response.ToJsonResult();
    }
}
