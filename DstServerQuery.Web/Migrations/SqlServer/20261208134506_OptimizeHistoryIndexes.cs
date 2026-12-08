using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DstServerQuery.Web.Migrations.SqlServer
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
                name: "IX_ServerHistoryItems_ServerId",
                table: "ServerHistoryItems");

            migrationBuilder.DropIndex(
                name: "IX_ServerHistories_Id_UpdateTime_Name",
                table: "ServerHistories");

            migrationBuilder.AlterColumn<string>(
                name: "Name",
                table: "ServerHistories",
                type: "nvarchar(max)",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(450)");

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
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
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
                type: "nvarchar(450)",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(max)");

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
                name: "IX_ServerHistoryItems_ServerId",
                table: "ServerHistoryItems",
                column: "ServerId");

            migrationBuilder.CreateIndex(
                name: "IX_ServerHistories_Id_UpdateTime_Name",
                table: "ServerHistories",
                columns: new[] { "Id", "UpdateTime", "Name" });
        }
    }
}
