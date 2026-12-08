using System.Numerics;
using System.Runtime.CompilerServices;

namespace DstServerQuery.Helpers;

public static class Utils
{
    public static int GetCharCount(ReadOnlySpan<char> input, char targetChar)
    {
        ref ushort r = ref Unsafe.As<char, ushort>(ref Unsafe.AsRef(input.GetPinnableReference()));
        int count = 0;
        int length = input.Length;
        Vector<ushort> testVector = new(targetChar);
        int index = 0;

        for (; index + Vector<ushort>.Count <= length; index += Vector<ushort>.Count)
        {
            var val = Vector.Equals(Vector.LoadUnsafe(ref Unsafe.Add(ref r, index)), testVector) & Vector<ushort>.One;
            count += Vector.Sum(val);
        }

        for (; index < length; index++)
        {
            count += input[index] == targetChar ? 1 : 0;
        }
        return count;
    }
}
