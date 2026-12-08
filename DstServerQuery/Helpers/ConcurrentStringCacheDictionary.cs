using System.Buffers;
using System.Collections.Concurrent;
using System.Text;

namespace DstServerQuery.Helpers;

/// <summary>
/// 线程安全的字符串去重缓存
/// </summary>
public class ConcurrentStringCacheDictionary
{
    public ConcurrentDictionary<string, string> Dictionary { get; } = new();
    private readonly ConcurrentDictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> _cacheAlternateLookup;
    private readonly int _maxCount;
    private int _count;

    /// <param name="maxCount">缓存上限, 超过后整体清空, 避免长期运行只增不减</param>
    public ConcurrentStringCacheDictionary(int maxCount = 100_000)
    {
        _maxCount = maxCount;
        _cacheAlternateLookup = Dictionary.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    public string GetOrAdd(ReadOnlySpan<char> chars)
    {
        if (_cacheAlternateLookup.TryGetValue(chars, out var str))
        {
            return str;
        }

        str = chars.ToString();
        if (Dictionary.TryAdd(str, str) && Interlocked.Increment(ref _count) > _maxCount)
        {
            Dictionary.Clear();
            Interlocked.Exchange(ref _count, 0);
        }
        return str;
    }

    public string GetOrAdd(ReadOnlySpan<byte> bytes)
    {
        var charLen = Encoding.UTF8.GetCharCount(bytes);
        char[]? sharedBuffer = null;
        Span<char> buffer = charLen <= 256 ? stackalloc char[256] : (sharedBuffer = ArrayPool<char>.Shared.Rent(charLen));
        try
        {
            var writenLen = Encoding.UTF8.GetChars(bytes, buffer);
            return GetOrAdd(buffer[..writenLen]);
        }
        finally
        {
            if (sharedBuffer is not null)
            {
                ArrayPool<char>.Shared.Return(sharedBuffer);
            }
        }
    }
}
