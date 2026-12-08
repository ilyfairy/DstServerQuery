using System.Diagnostics;
using System.Text.RegularExpressions;

namespace DstServerQuery.Web.Helpers.ServerQueryer;

/// <summary>
/// 用户输入的正则 (不可信)<br/>
/// 单次匹配有超时, 另外从创建开始还有总时长上限: 要对几万个服务器/模组逐个匹配, 只靠单次超时总耗时仍可能很长
/// </summary>
public sealed class UserRegex
{
    public static TimeSpan MatchTimeout { get; } = TimeSpan.FromMilliseconds(100);
    public static TimeSpan TotalTimeout { get; } = TimeSpan.FromSeconds(3);

    private readonly Regex _regex;
    private readonly long _startTimestamp = Stopwatch.GetTimestamp();

    /// <exception cref="ArgumentException">正则语法错误</exception>
    public UserRegex(string pattern, bool ignoreCase = true)
    {
        _regex = new Regex(pattern, ignoreCase ? RegexOptions.IgnoreCase | RegexOptions.CultureInvariant : RegexOptions.None, MatchTimeout);
    }

    /// <exception cref="RegexMatchTimeoutException">单次匹配或总时长超时</exception>
    public bool IsMatch(string? input)
    {
        if (input is null)
            return false;
        if (Stopwatch.GetElapsedTime(_startTimestamp) > TotalTimeout)
            throw new RegexMatchTimeoutException(input, _regex.ToString(), TotalTimeout);
        return _regex.IsMatch(input);
    }

    /// <summary>
    /// 是否是匹配超时 (PLINQ 会把异常包在 AggregateException 里)
    /// </summary>
    public static bool IsTimeout(Exception ex) => ex is RegexMatchTimeoutException
        || ex is AggregateException aggregate && aggregate.Flatten().InnerExceptions.Any(v => v is RegexMatchTimeoutException);
}
