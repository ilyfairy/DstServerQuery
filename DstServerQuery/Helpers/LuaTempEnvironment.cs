using DstDownloaders.Helpers;
using MoonSharp.Interpreter;
using MoonSharp.Interpreter.CoreLib;

namespace DstServerQuery.Helpers;

/// <summary>
/// 执行大厅数据里的Lua代码 (不可信输入)<br/>
/// 由 <see cref="LuaSandbox"/> 限制指令数/时间/内存/语法深度. 只是解析失败时的回退路径, 调用频率不高, 每次新建Script的开销可以接受
/// </summary>
public class LuaTempEnvironment
{
    public static LuaTempEnvironment Instance { get; set; } = new();

    private const string ResultName = "__dst_chunk_result";

    /// <summary>
    /// 执行Lua代码, 返回代码的返回值; 失败/超出限制/输入是二进制dump时返回null
    /// </summary>
    public DynValue? DoChunk(ReadOnlyMemory<char> code)
    {
        // 以这个前缀开头的字符串会被MoonSharp当作字节码加载
        if (code.Span.StartsWith(StringModule.BASE64_DUMP_HEADER))
            return null;

        try
        {
            // LuaSandbox只返回全局表, 把代码包成函数, 返回值存到全局变量里
            var wrapped = string.Concat($"{ResultName} = (function(...)\n", code.Span, "\nend)()");
            return LuaSandbox.Execute(wrapped.AsMemory()).Get(ResultName);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
