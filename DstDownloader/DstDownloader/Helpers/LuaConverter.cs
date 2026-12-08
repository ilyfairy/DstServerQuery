using System.Diagnostics;
using MoonSharp.Interpreter;

namespace DstDownloaders.Helpers;

public static class LuaConverter
{
    private static readonly Dictionary<int, object> _int32Cache = new();
    private static readonly HashSet<string> _stringCache = new();

    private static readonly object _true = true, _false = false;

    static LuaConverter()
    {
        for (int i = 0; i < 1000; i++)
        {
            _int32Cache[i] = i;
        }
        for (int i = 1000; i < 10000; i += 100)
        {
            _int32Cache[i] = i;
        }
        for (int i = 10000; i <= 100000; i += 10000)
        {
            _int32Cache[i] = i;
        }

        for (int i = 0; i < 1000; i++)
        {
            _stringCache.Add(i.ToString());
        }
        for (int i = 1000; i < 10000; i += 100)
        {
            _stringCache.Add(i.ToString());
        }
        for (int i = 10000; i <= 100000; i += 10000)
        {
            _stringCache.Add(i.ToString());
        }
        //foreach (var item in (ReadOnlySpan<string>)[
        //    string.Empty,
        //    "auto", "Auto", "AUTO",
        //    "Yes", "No", "yes", "no", "YES", "NO",
        //    "image/png", "client_only_mod", "utility", "tweak",
        //    "Disabled", "Enabled", 
        //    ])
        //{
        //    _stringCache.Add(item);
        //}
    }

    /// <summary>
    /// 表的最大嵌套深度
    /// </summary>
    public const int MaxDepth = 32;
    /// <summary>
    /// 单次转换最多转换的值数量, 防止共享子表被重复展开导致指数膨胀
    /// </summary>
    public const int MaxNodes = 10000;

    /// <summary>
    /// 转换为CLR对象, 超过深度/数量上限的部分和循环引用的表转换为null
    /// </summary>
    public static object? ToClrObject(object luaValue)
    {
        int budget = MaxNodes;
        return ToClrObject(luaValue, new HashSet<Table>(ReferenceEqualityComparer.Instance), ref budget);
    }

    private static object? ToClrObject(object luaValue, HashSet<Table> path, ref int budget)
    {
        if (--budget < 0)
            return null;

        if(luaValue is DynValue dyn)
        {
            luaValue = dyn.ToObject();
        }

        if(luaValue is Table table)
        {
            if (path.Count >= MaxDepth || !path.Add(table)) // 太深或循环引用
                return null;
            try
            {
                return TableToClrObject(table, path, ref budget);
            }
            finally
            {
                path.Remove(table);
            }
        }

        if (luaValue is int or double or string or float or bool)
        {
            Debug.Assert(luaValue is double or string or bool);
            return luaValue;
        }

         return null;
    }

    private static object TableToClrObject(Table table, HashSet<Table> path, ref int budget)
    {
        bool isArray = true;
        int minValue = 1;
        int maxValue = table.Length;
        foreach (var item in table.Keys)
        {
            if(item.IsNumber)
            {
                minValue = int.Min((int)item.Number, minValue);
                maxValue = int.Max((int)item.Number, maxValue);
                break;
            }
            else
            {
                isArray = false;
                break;
            }
        }
        if(minValue != 1 || maxValue != table.Length)
        {
            isArray = false;
        }

        if(isArray)
        {
            var list = new List<object?>();
            for (int i = minValue; i <= maxValue && budget > 0; i++)
            {
                list.Add(ToClrObject(table.Get(i), path, ref budget));
            }
            return list.ToArray();
        }
        else
        {
            var dict = new Dictionary<string, object?>();
            foreach (var item in table.Pairs)
            {
                if (budget <= 0)
                    break;
                if (!item.Key.IsString)
                    continue;

                dict.Add(item.Key.String, ToClrObject(item.Value, path, ref budget));
            }
            return dict;
        }
    }

    public static object CachePrimitive(object value)
    {
        return value switch
        {
            int i32 => _int32Cache.TryGetValue(i32, out var i32Object) ? i32Object : i32,
            bool b => b ? _true : _false,
            string str => str,
            _ => value,
        };
    }

}
