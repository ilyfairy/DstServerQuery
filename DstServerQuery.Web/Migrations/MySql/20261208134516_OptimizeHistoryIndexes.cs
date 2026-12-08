using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DstServerQuery.Web.Migrations.MySql
{
    /// <inheritdoc />
    public partial class OptimizeHistoryIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TagColors_Name",
                table: "TagColors");

            migrationBuilder.DropIndex(
                name: "IX_ServerHistoryItems_Id_DateTime",
                table: "ServerHistoryItems");

            migrationBuilder.DropIndex(
                name: "IX_ServerHistories_Id_UpdateTime_Name",
                table: "ServerHistories");

            migrationBuilder.AlterColumn<string>(
                name: "Name",
                table: "ServerHistories",
                type: "longtext",
                nullable: false,
                collation: "utf8mb4_bin",
                oldClrType: typeof(string),
                oldType: "varchar(255)")
                .OldAnnotation("Relational:Collation", "utf8mb4_bin");

            migrationBuilder.CreateIndex(
                name: "IX_ServerHistoryItems_DateTime",
                table: "ServerHistoryItems",
                column: "DateTime");

            migrationBuilder.CreateIndex(
                name: "IX_ServerHistoryItems_ServerId_DateTime",
                table: "ServerHistoryItems",
                columns: new[] { "ServerId", "DateTime" });

            migrationBuilder.CreateIndex(
                name: "IX_ServerHistoryCountInfos_UpdateDate",
                table: "ServerHistoryCountInfos",
                column: "UpdateDate");

            migrationBuilder.CreateIndex(
                name: "IX_ServerHistories_UpdateTime",
                table: "ServerHistories",
                column: "UpdateTime");

            // MySQL的外键需要以ServerId开头的索引, 要在 (ServerId, DateTime) 建好之后才能删除旧索引
            migrationBuilder.DropIndex(
                name: "IX_ServerHistoryItems_ServerId",
                table: "ServerHistoryItems");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // 先恢复外键用的ServerId索引, 再删除 (ServerId, DateTime)
            migrationBuilder.CreateIndex(
                name: "IX_ServerHistoryItems_ServerId",
                table: "ServerHistoryItems",
                column: "ServerId");

            migrationBuilder.DropIndex(
                name: "IX_ServerHistoryItems_DateTime",
                table: "ServerHistoryItems");

            migrationBuilder.DropIndex(
                name: "IX_ServerHistoryItems_ServerId_DateTime",
                table: "ServerHistoryItems");

            migrationBuilder.DropIndex(
                name: "IX_ServerHistoryCountInfos_UpdateDate",
                table: "ServerHistoryCountInfos");

            migrationBuilder.DropIndex(
                name: "IX_ServerHistories_UpdateTime",
                table: "ServerHistories");

            migrationBuilder.AlterColumn<string>(
                name: "Name",
                table: "ServerHistories",
                type: "varchar(255)",
                nullable: false,
                collation: "utf8mb4_bin",
                oldClrType: typeof(string),
                oldType: "longtext")
                .OldAnnotation("Relational:Collation", "utf8mb4_bin");

            migrationBuilder.CreateIndex(
                name: "IX_TagColors_Name",
                table: "TagColors",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ServerHistoryItems_Id_DateTime",
                table: "ServerHistoryItems",
                columns: new[] { "Id", "DateTime" });

            migrationBuilder.CreateIndex(
                name: "IX_ServerHistories_Id_UpdateTime_Name",
                table: "ServerHistories",
                columns: new[] { "Id", "UpdateTime", "Name" });
        }
    }
}
