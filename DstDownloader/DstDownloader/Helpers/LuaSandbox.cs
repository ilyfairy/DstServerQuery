using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using MoonSharp.Interpreter;
using MoonSharp.Interpreter.Debugging;

namespace DstDownloaders.Helpers;

/// <summary>
/// 执行不可信的lua代码(例如创意工坊作者可控的modinfo.lua)<br/>
/// 每次执行都新建Script, 不同代码之间互不污染, 也可以多线程并发执行<br/>
/// 通过调试器钩子在每条指令前检查: 指令数, 执行时间, 内存分配, 剩余栈空间
/// </summary>
public sealed class LuaSandbox : IDebugger
{
    public static long MaxInstructions { get; set; } = 5_000_000;
    public static TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>
    /// 执行期间当前线程最多分配的字节数
    /// </summary>
    public static long MaxAllocatedBytes { get; set; } = 64 * 1024 * 1024;
    /// <summary>
    /// string.rep/gsub/format/table.concat 单次调用能生成的最大字符串长度
    /// </summary>
    public static int MaxStringLength { get; set; } = 4 * 1024 * 1024;
    /// <summary>
    /// 估算的语法树最大深度; lua5.1本身限制嵌套200层, 这里宽松一些
    /// </summary>
    public const int MaxSyntaxDepth = 1000;
    private const int ThreadStackSize = 16 * 1024 * 1024;

    private const CoreModules Modules = CoreModules.String | CoreModules.Math | CoreModules.Bit32 | CoreModules.Table | CoreModules.TableIterators | CoreModules.Metatables | CoreModules.Basic;

    private readonly Stopwatch _stopwatch = new();
    private long _startAllocatedBytes;
    private long _instructions;
    private LuaSandboxException? _error;

    private LuaSandbox() { }

    /// <summary>
    /// 在新的Script中执行代码, 返回执行后的全局表
    /// </summary>
    /// <exception cref="LuaSandboxException">超出限制</exception>
    /// <exception cref="InterpreterException">语法错误或运行时错误</exception>
    public static Table Execute(ReadOnlyMemory<char> code, Action<Table>? initGlobals = null)
    {
        // MoonSharp的语法分析和编译是递归的, 嵌套过深会栈溢出直接杀死进程, 先粗略估算深度
        if (EstimateSyntaxDepth(code.Span) > MaxSyntaxDepth)
            throw new LuaSandboxException($"语法嵌套过深, 超过 {MaxSyntaxDepth}");

        // 在独立的大栈线程中执行, 不依赖调用方线程剩余的栈空间
        Table? result = null;
        Exception? exception = null;
        var thread = new Thread(() =>
        {
            try
            {
                var script = CreateScript();
                initGlobals?.Invoke(script.Globals);

                var function = script.LoadString(code);
                script.AttachDebugger(new LuaSandbox()); // 在LoadString之后附加, 避免调试器保存源码
                script.Call(function);
                result = script.Globals;
            }
            catch (Exception e)
            {
                exception = e;
            }
        }, ThreadStackSize);
        thread.Start();
        thread.Join();

        if (exception is not null)
            ExceptionDispatchInfo.Throw(exception);
        return result!;
    }

    /// <summary>
    /// 粗略估算语法树深度: 括号/代码块的嵌套层数, 加上每层中连续的运算符/调用/索引数量(运算符链在语法树上也是逐层嵌套的)
    /// </summary>
    public static int EstimateSyntaxDepth(ReadOnlySpan<char> code)
    {
        Stack<int> levels = new(); // 外层未结束的连续运算符数量
        int run = 0, savedRuns = 0, maxDepth = 0;
        bool afterValue = false; // 上一个token是值的结尾(名字/数字/字符串/右括号)

        void Open(bool countAsSuffix)
        {
            levels.Push(run + (countAsSuffix ? 1 : 0));
            savedRuns += levels.Peek();
            run = 0;
        }
        void Close()
        {
            if (levels.Count == 0)
                return;
            savedRuns -= levels.Peek();
            run = levels.Pop();
        }

        int i = 0;
        while (i < code.Length)
        {
            char c = code[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '-' && i + 1 < code.Length && code[i + 1] == '-') // 注释
            {
                i += 2;
                if (LongBracketLevel(code, i) is int commentLevel)
                    i = SkipLongBracket(code, i, commentLevel);
                else
                    while (i < code.Length && code[i] != '\n') i++;
                continue;
            }

            bool isValue = false;
            if (c is '"' or '\'' || LongBracketLevel(code, i) is not null) // 字符串
            {
                if (afterValue) run++; // f"str" 调用
                if (c is '"' or '\'')
                {
                    for (i++; i < code.Length && code[i] != c && code[i] != '\n'; i++)
                        if (code[i] == '\\') i++;
                    i++;
                }
                else
                {
                    i = SkipLongBracket(code, i, LongBracketLevel(code, i)!.Value);
                }
                isValue = true;
            }
            else if (char.IsLetterOrDigit(c) || c == '_')
            {
                int start = i++;
                bool isNumber = char.IsDigit(c);
                while (i < code.Length && (char.IsLetterOrDigit(code[i]) || code[i] == '_'
                    || isNumber && (code[i] == '.' || code[i] is '+' or '-' && code[i - 1] is 'e' or 'E' or 'p' or 'P'))) // 1.5e+10
                {
                    i++;
                }
                var word = code[start..i];
                switch (word)
                {
                    case "function" or "do" or "if" or "repeat":
                        Open(false);
                        break;
                    case "end" or "until":
                        Close();
                        isValue = word is "end"; // function...end 可以作为值
                        break;
                    case "and" or "or" or "not":
                        run++;
                        break;
                    case "local" or "return" or "then" or "else" or "elseif" or "while" or "for" or "in" or "break" or "goto":
                        run = 0;
                        break;
                    default:
                        if (afterValue && !isNumber) // 两个值相邻: 新语句开始
                            run = 0;
                        isValue = true;
                        break;
                }
            }
            else
            {
                int operatorStart = i++;
                // 多字符运算符 == ~= <= >= .. ... // :: 当成一个token
                while (i < code.Length && c is '=' or '~' or '<' or '>' or '.' or '/' or ':' && (code[i] == '=' || code[i] == c))
                    i++;

                switch (c)
                {
                    case '(' or '[' or '{':
                        Open(afterValue); // 跟在值后面是调用/索引
                        break;
                    case ')' or ']' or '}':
                        Close();
                        isValue = true;
                        break;
                    case '=' when i - operatorStart == 1: // 赋值
                    case ',' or ';':
                        run = 0;
                        break;
                    default:
                        run++; // 运算符和 . :
                        break;
                }
            }

            afterValue = isValue;
            maxDepth = Math.Max(maxDepth, levels.Count + savedRuns + run);
        }
        return maxDepth;

        static int? LongBracketLevel(ReadOnlySpan<char> code, int i)
        {
            if (i >= code.Length || code[i] != '[')
                return null;
            int j = i + 1;
            while (j < code.Length && code[j] == '=') j++;
            return j < code.Length && code[j] == '[' ? j - i - 1 : null;
        }

        static int SkipLongBracket(ReadOnlySpan<char> code, int i, int level)
        {
            var close = "]" + new string('=', level) + "]";
            int end = code[i..].IndexOf(close);
            return end < 0 ? code.Length : i + end + close.Length;
        }
    }

    private static Script CreateScript()
    {
        Script script = new(Modules, fastStackSize: 16384);
        script.Options.DebugPrint = v => { };
        script.DebuggerEnabled = false;
        script.Globals["locale"] = "zh";

        script.DoString("""
            ChooseTranslationTable = function(tbl)
            	return tbl[locale] or tbl[1]
            end
            """.AsMemory());

        // 这些函数一次调用就能生成超大字符串或大量返回值, 指令钩子来不及拦截, 调用前先估算结果大小
        var stringTable = script.Globals.Get("string").Table!;
        var tableTable = script.Globals.Get("table").Table!;
        Guard(stringTable, "rep", args => Number(args[1]) * (Length(args[0]) + Length(args[2])) > MaxStringLength);
        Guard(stringTable, "gsub", args => EstimateGsubLength(args[0].CastToString() ?? "", args[2]) > MaxStringLength);
        Guard(stringTable, "format", args => Enumerable.Range(1, Math.Max(args.Count - 1, 0)).Sum(i => Length(args[i]) * 2 + 400) + Length(args[0]) > MaxStringLength); // 宽度最多两位数字, %q最多翻倍
        Guard(tableTable, "concat", args => EstimateConcatLength(args) > MaxStringLength);
        Guard(tableTable, "unpack", args => Number(args[2], args[0].Table?.Length ?? 0) - Number(args[1], 1) > 10000);
        Guard(script.Globals, "unpack", args => Number(args[2], args[0].Table?.Length ?? 0) - Number(args[1], 1) > 10000);

        return script;
    }

    private static long Length(DynValue value) => value.CastToString()?.Length ?? 0;
    private static long Number(DynValue value, long defaultValue = 0) => value.CastToNumber() is double d ? (long)Math.Clamp(d, -1e15, 1e15) : defaultValue;

    private static void Guard(Table owner, string name, Func<CallbackArguments, bool> isTooLarge)
    {
        var original = owner.Get(name);
        if (original.Type is not DataType.ClrFunction)
            return;

        owner[name] = DynValue.NewCallback((ctx, args) =>
        {
            if (isTooLarge(args))
                throw new ScriptRuntimeException($"{name}: 结果过大");
            return original.Callback.ClrCallback(ctx, args);
        }, name);
    }

    private static long EstimateGsubLength(string s, DynValue repl)
    {
        // 每次匹配插入一次repl; 匹配互不重叠, 所以repl中每个%n引用的捕获总长度不超过s.Length
        long perMatch = repl.Type switch
        {
            DataType.String => repl.String!.Length,
            DataType.Table => repl.Table!.Values.Select(Length).DefaultIfEmpty(0).Max(),
            _ => 0, // 函数替换会执行lua指令, 由指令钩子检查
        };
        long captures = repl.Type is DataType.String ? repl.String!.Count(c => c == '%') * (long)s.Length : 0;
        return s.Length + (s.Length + 1L) * perMatch + captures;
    }

    private static long EstimateConcatLength(CallbackArguments args)
    {
        var table = args[0].Table;
        if (table is null)
            return 0;
        long sepLength = Length(args[1]);
        long start = Number(args[2], 1);
        long end = Number(args[3], table.Length);
        if (end - start > MaxStringLength)
            return long.MaxValue;

        long length = 0;
        for (long i = start; i <= end && length <= MaxStringLength; i++)
        {
            length += Length(table.Get(DynValue.NewNumber(i))) + sepLength;
        }
        return length;
    }

    // 每条指令执行前都会调用, 包括table.sort/gsub等回调里的嵌套执行
    bool IDebugger.IsPauseRequested()
    {
        // 错误是粘性的: lua代码或库函数吞掉异常后, 下一条指令仍然会失败
        if (_error is not null)
            throw _error;

        // 元方法/回调的嵌套执行会递归C#栈, 栈溢出无法捕获会直接杀死进程
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
            throw _error = new LuaSandboxException("调用层级过深");

        if (_instructions == 0) // 从第一条指令开始计算, 不算附加调试器时生成字节码文本的分配
        {
            _startAllocatedBytes = GC.GetAllocatedBytesForCurrentThread();
            _stopwatch.Start();
        }

        if (++_instructions > MaxInstructions)
            throw _error = new LuaSandboxException($"执行指令数超过上限 {MaxInstructions}");

        // 每条指令都检查: s = s..s 这类代码几条指令就能让字符串翻倍
        if (GC.GetAllocatedBytesForCurrentThread() - _startAllocatedBytes > MaxAllocatedBytes)
            throw _error = new LuaSandboxException($"内存分配超过上限 {MaxAllocatedBytes / 1024 / 1024}MB");

        if ((_instructions & 1023) == 0 && _stopwatch.Elapsed > Timeout)
            throw _error = new LuaSandboxException($"执行超时 {Timeout.TotalSeconds}s");
        return false;
    }

    DebuggerAction IDebugger.GetAction(int ip, SourceRef sourceref) => new() { Action = DebuggerAction.ActionType.Run };
    DebuggerCaps IDebugger.GetDebuggerCaps() => 0;
    void IDebugger.SetDebugService(DebugService debugService) { }
    void IDebugger.SetSourceCode(SourceCode sourceCode) { }
    void IDebugger.SetByteCode(string[] byteCode) { }
    bool IDebugger.SignalRuntimeException(ScriptRuntimeException ex) => false;
    void IDebugger.SignalExecutionEnded() { }
    void IDebugger.Update(WatchType watchType, IEnumerable<WatchItem> items) { }
    List<DynamicExpression> IDebugger.GetWatchItems() => [];
    void IDebugger.RefreshBreakpoints(IEnumerable<SourceRef> refs) { }
}

public class LuaSandboxException(string message) : Exception(message);
