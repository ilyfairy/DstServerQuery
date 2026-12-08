using DstServerQuery.EntityFrameworkCore.Model.Entities;
using System.Diagnostics.CodeAnalysis;

namespace DstServerQuery.Web.Helpers;

public class DstPlayerEqualityComparer : IEqualityComparer<DstPlayer>
{
    public static DstPlayerEqualityComparer Instance { get; } = new DstPlayerEqualityComparer();

    public bool Equals(DstPlayer? x, DstPlayer? y) => x?.Id == y?.Id;

    public int GetHashCode([DisallowNull] DstPlayer obj) => obj.Id?.GetHashCode() ?? 0; // 大厅数据不可信, Id可能为null
}
