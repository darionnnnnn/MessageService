using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageService.Data.Data.Migrations.SqlServer
{
    /// <inheritdoc />
    public partial class AddViewerRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // 1. 建新表
            migrationBuilder.CreateTable(
                name: "ViewerRules",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Kind = table.Column<int>(type: "int", nullable: false),
                    Keyword = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    UserId = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ApplyToAllGroups = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ViewerRules", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ViewerRuleGroups",
                columns: table => new
                {
                    ViewerRuleId = table.Column<int>(type: "int", nullable: false),
                    GroupId = table.Column<string>(type: "nvarchar(450)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ViewerRuleGroups", x => new { x.ViewerRuleId, x.GroupId });
                    table.ForeignKey(
                        name: "FK_ViewerRuleGroups_ViewerRules_ViewerRuleId",
                        column: x => x.ViewerRuleId,
                        principalTable: "ViewerRules",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ViewerRules_Kind",
                table: "ViewerRules",
                column: "Kind");

            // 2. 搬資料：關鍵字規則 (Kind = 0) 與人員規則 (Kind = 1)
            migrationBuilder.Sql(@"
SET IDENTITY_INSERT ViewerRules ON;

INSERT INTO ViewerRules (Id, Kind, Keyword, UserId, ApplyToAllGroups)
SELECT Id, 0, Keyword, NULL, ApplyToAllGroups
FROM HighlightKeywords;

INSERT INTO ViewerRules (Id, Kind, Keyword, UserId, ApplyToAllGroups)
SELECT
    Id + (SELECT COALESCE(MAX(Id), 0) FROM HighlightKeywords),
    1,
    NULL,
    UserId,
    CASE WHEN GroupId IS NULL THEN 1 ELSE 0 END
FROM HighlightUsers;

SET IDENTITY_INSERT ViewerRules OFF;

INSERT INTO ViewerRuleGroups (ViewerRuleId, GroupId)
SELECT HighlightKeywordId, GroupId
FROM HighlightKeywordGroups;

INSERT INTO ViewerRuleGroups (ViewerRuleId, GroupId)
SELECT
    Id + (SELECT COALESCE(MAX(Id), 0) FROM HighlightKeywords),
    GroupId
FROM HighlightUsers
WHERE GroupId IS NOT NULL;
");

            // 3. 刪舊表
            migrationBuilder.DropTable(name: "HighlightKeywordGroups");
            migrationBuilder.DropTable(name: "HighlightUsers");
            migrationBuilder.DropTable(name: "HighlightKeywords");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // 1. 重建舊表
            migrationBuilder.CreateTable(
                name: "HighlightKeywords",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Keyword = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ApplyToAllGroups = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HighlightKeywords", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "HighlightUsers",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    GroupId = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HighlightUsers", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "HighlightKeywordGroups",
                columns: table => new
                {
                    HighlightKeywordId = table.Column<int>(type: "int", nullable: false),
                    GroupId = table.Column<string>(type: "nvarchar(450)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HighlightKeywordGroups", x => new { x.HighlightKeywordId, x.GroupId });
                    table.ForeignKey(
                        name: "FK_HighlightKeywordGroups_HighlightKeywords_HighlightKeywordId",
                        column: x => x.HighlightKeywordId,
                        principalTable: "HighlightKeywords",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            // 2. 搬回資料
            // 有損還原：舊模型的 HighlightUsers 一列只有一個 GroupId，新模型的人員規則可以指定多個群組。
            // 降級時多群組的人員規則只留字母序最小的那一個群組，其餘無法表達、會被丟掉。
            // 這是回退到舊版程式碼的最後手段，不是資料層的常態操作。
            migrationBuilder.Sql(@"
SET IDENTITY_INSERT HighlightKeywords ON;

INSERT INTO HighlightKeywords (Id, Keyword, ApplyToAllGroups)
SELECT Id, Keyword, ApplyToAllGroups
FROM ViewerRules
WHERE Kind = 0;

SET IDENTITY_INSERT HighlightKeywords OFF;

INSERT INTO HighlightKeywordGroups (HighlightKeywordId, GroupId)
SELECT g.ViewerRuleId, g.GroupId
FROM ViewerRuleGroups g
INNER JOIN ViewerRules r ON r.Id = g.ViewerRuleId
WHERE r.Kind = 0;

SET IDENTITY_INSERT HighlightUsers ON;

INSERT INTO HighlightUsers (Id, UserId, GroupId)
SELECT
    r.Id - (SELECT COALESCE(MAX(Id), 0) FROM HighlightKeywords),
    r.UserId,
    CASE WHEN r.ApplyToAllGroups = 1 THEN NULL
         ELSE (SELECT MIN(g.GroupId) FROM ViewerRuleGroups g WHERE g.ViewerRuleId = r.Id)
    END
FROM ViewerRules r
WHERE r.Kind = 1;

SET IDENTITY_INSERT HighlightUsers OFF;
");

            // 3. 刪新表
            migrationBuilder.DropTable(name: "ViewerRuleGroups");
            migrationBuilder.DropTable(name: "ViewerRules");
        }
    }
}
