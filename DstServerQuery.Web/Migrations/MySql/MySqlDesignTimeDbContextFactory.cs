using DstServerQuery.EntityFrameworkCore.Model;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace DstServerQuery.Web.Migrations.MySql;

/// <summary>
/// dotnet ef 生成MySql迁移时使用: 运行时的 ServerVersion.AutoDetect 需要连接数据库, 设计时用固定版本
/// </summary>
public class MySqlDesignTimeDbContextFactory : IDesignTimeDbContextFactory<MySqlDstDbContext>
{
    public MySqlDstDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<MySqlDstDbContext>()
            .UseMySql("Server=localhost;Database=Dst", new MySqlServerVersion(new Version(8, 0)), v => v.MigrationsAssembly("DstServerQuery.Web"))
            .Options;
        return new MySqlDstDbContext(options);
    }
}
