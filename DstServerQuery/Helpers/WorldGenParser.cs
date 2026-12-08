using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using DstDownloaders.Helpers;
using DstServerQuery.Models.Lobby;
using MoonSharp.Interpreter;

namespace DstServerQuery.Helpers;

/// <summary>
/// 解析大厅详情的 worldgen 字段 (不可信输入, 所有错误都抛 <see cref="InvalidDataException"/>)<br/>
/// 格式: return {str="base64"}, base64 解码后是 16 字节头 + zlib 压缩的 lua: return {{地上}, {洞穴}}
/// </summary>
public static partial class WorldGenParser
{
    public const int MaxDecompressedSize = 256 * 1024;
    private const int HeaderSize = 16;
    private const int MaxWorlds = 256; // 多层世界的服务器有几十个世界
    private const int MaxOverrides = 1000;
    private const int MaxStringLength = 4096;

    // 也有 return {["str"]="..."} 的写法
    [GeneratedRegex("""^\s*return\s*\{\s*(?:str|\[\s*"str"\s*\])\s*=\s*"([A-Za-z0-9+/=]*)"\s*,?\s*\}\s*$""")]
    private static partial Regex WrapperRegex();

    /// <exception cref="InvalidDataException">格式不正确, 解压失败, lua执行失败或超出限制</exception>
    public static LobbyWorldGen[] Parse(string worldgen) => ParseLua(Decode(worldgen));

    /// <summary>
    /// 解码出 lua 文本
    /// </summary>
    /// <exception cref="InvalidDataException"></exception>
    public static string Decode(string worldgen)
    {
        // 压缩后的数据不会比解压上限大很多, 先限制长度再跑正则和解码
        if (worldgen.Length > MaxDecompressedSize * 2)
            throw new InvalidDataException("worldgen 过长");
        var match = WrapperRegex().Match(worldgen);
        if (!match.Success)
            throw new InvalidDataException("worldgen 格式不正确");

        byte[] data;
        try
        {
            data = Convert.FromBase64String(match.Groups[1].Value);
        }
        catch (FormatException)
        {
            throw new InvalidDataException("worldgen base64 不正确");
        }

        // 头部是 4 个小端 uint32: 1, 头部长度, 解压后大小, 压缩后大小
        if (data.Length < HeaderSize
            || BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4)) != HeaderSize
            || BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12)) != data.Length - HeaderSize)
            throw new InvalidDataException("worldgen 头部不正确");
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8));
        if (size > MaxDecompressedSize)
            throw new InvalidDataException($"worldgen 解压后超过 {MaxDecompressedSize / 1024}KB");

        var buffer = new byte[size];
        try
        {
            using var zlib = new ZLibStream(new MemoryStream(data, HeaderSize, data.Length - HeaderSize), CompressionMode.Decompress);
            zlib.ReadExactly(buffer);
            if (zlib.ReadByte() != -1)
                throw new InvalidDataException("worldgen 解压后大小和头部不一致");
        }
        catch (EndOfStreamException)
        {
            throw new InvalidDataException("worldgen 解压后大小和头部不一致");
        }
        // 损坏的压缩数据 ZLibStream 本身抛的就是 InvalidDataException
        return Encoding.UTF8.GetString(buffer);
    }

    /// <summary>
    /// 执行解码后的 lua, 转换成世界列表
    /// </summary>
    /// <exception cref="InvalidDataException"></exception>
    public static LobbyWorldGen[] ParseLua(string lua)
    {
        Table globals;
        try
        {
            // 沙箱只返回全局表, 所以把整段代码包进函数, 返回值存到全局变量; 前缀也避免了 lua 被当成字节码加载
            globals = LuaSandbox.Execute($"worldgen = (function()\n{lua}\nend)()".AsMemory());
        }
        catch (Exception e) when (e is LuaSandboxException or InterpreterException)
        {
            throw new InvalidDataException($"worldgen lua 执行失败: {e.Message}", e);
        }

        if (globals.Get("worldgen").Table is not { } worlds)
            throw new InvalidDataException("worldgen 不是表");

        List<LobbyWorldGen> result = [];
        for (int i = 1; i <= Math.Min(worlds.Length, MaxWorlds); i++)
        {
            if (worlds.Get(i).Table is { } world)
                result.Add(ToWorld(world));
        }
        return [.. result];
    }

    private static LobbyWorldGen ToWorld(Table world)
    {
        string? Get(string key) => AsString(world.Get(key));

        Dictionary<string, string> overrides = [];
        if (world.Get("overrides").Table is { } table)
        {
            foreach (var pair in table.Pairs.Take(MaxOverrides))
            {
                if (AsString(pair.Key) is { } key && AsString(pair.Value) is { } value)
                    overrides[key] = value;
            }
        }

        return new()
        {
            Location = Get("location"),
            Id = Get("id"),
            SettingsId = Get("settings_id"),
            SettingsName = Get("settings_name"),
            SettingsDesc = Get("settings_desc"),
            WorldgenId = Get("worldgen_id"),
            WorldgenName = Get("worldgen_name"),
            WorldgenDesc = Get("worldgen_desc"),
            Playstyle = Get("playstyle"),
            Overrides = overrides,
        };
    }

    // 只要字符串, 数字和布尔值 (有的选项值是数字), 表和函数忽略
    private static string? AsString(DynValue value)
    {
        var text = value.Type switch
        {
            DataType.String => value.String,
            DataType.Number or DataType.Boolean => value.ToPrintString(),
            _ => null,
        };
        return text is { Length: <= MaxStringLength } ? text : null;
    }
}
