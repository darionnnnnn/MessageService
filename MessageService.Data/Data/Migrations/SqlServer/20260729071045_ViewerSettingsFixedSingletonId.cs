using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageService.Data.Migrations.SqlServer
{
    /// <inheritdoc />
    public partial class ViewerSettingsFixedSingletonId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // SQL Server 不能直接改掉欄位的 IDENTITY，EF 會在產生指令時就拒絕，所以整欄拿掉重建。
            // ViewerSettings 是單列表（Id 固定為 1），重建時用預設值 1 補上，那一列的其他欄位不受影響。
            migrationBuilder.DropPrimaryKey(name: "PK_ViewerSettings", table: "ViewerSettings");
            migrationBuilder.DropColumn(name: "Id", table: "ViewerSettings");
            migrationBuilder.AddColumn<int>(
                name: "Id", table: "ViewerSettings", type: "int", nullable: false, defaultValue: 1);
            migrationBuilder.AddPrimaryKey(name: "PK_ViewerSettings", table: "ViewerSettings", column: "Id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropPrimaryKey(name: "PK_ViewerSettings", table: "ViewerSettings");
            migrationBuilder.DropColumn(name: "Id", table: "ViewerSettings");
            migrationBuilder.AddColumn<int>(
                    name: "Id", table: "ViewerSettings", type: "int", nullable: false)
                .Annotation("SqlServer:Identity", "1, 1");
            migrationBuilder.AddPrimaryKey(name: "PK_ViewerSettings", table: "ViewerSettings", column: "Id");
        }
    }
}
