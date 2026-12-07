using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261207010000_AddVisitorEnglishContent")]
public class AddVisitorEnglishContent : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>("NameEn", "buildings", type: "text", nullable: true);
        migrationBuilder.AddColumn<string>("NameEn", "floors", type: "text", nullable: true);
        migrationBuilder.AddColumn<string>("NameEn", "galleries", type: "text", nullable: true);
        migrationBuilder.AddColumn<string>("DescriptionEn", "galleries", type: "text", nullable: true);
        migrationBuilder.AddColumn<string>("NameEn", "indoor_maps", type: "text", nullable: true);
        migrationBuilder.AddColumn<string>("LabelEn", "map_markers", type: "text", nullable: true);
        migrationBuilder.AddColumn<string>("LabelEn", "map_nodes", type: "text", nullable: true);
        migrationBuilder.AddColumn<string>("NameEn", "topics", type: "text", nullable: true);
        migrationBuilder.AddColumn<string>("DescriptionEn", "topics", type: "text", nullable: true);
        migrationBuilder.AddColumn<string>("BenefitsVi", "commerce_products", type: "text", nullable: true);
        migrationBuilder.AddColumn<string>("BenefitsEn", "commerce_products", type: "text", nullable: true);
        migrationBuilder.AddColumn<string>("NameEn", "commerce_products", type: "text", nullable: true);
        migrationBuilder.AddColumn<string>("TitleEn", "tour_versions", type: "text", nullable: true);
        migrationBuilder.AddColumn<string>("DescriptionEn", "tour_versions", type: "text", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("NameEn", "buildings");
        migrationBuilder.DropColumn("NameEn", "floors");
        migrationBuilder.DropColumn("NameEn", "galleries");
        migrationBuilder.DropColumn("DescriptionEn", "galleries");
        migrationBuilder.DropColumn("NameEn", "indoor_maps");
        migrationBuilder.DropColumn("LabelEn", "map_markers");
        migrationBuilder.DropColumn("LabelEn", "map_nodes");
        migrationBuilder.DropColumn("NameEn", "topics");
        migrationBuilder.DropColumn("DescriptionEn", "topics");
        migrationBuilder.DropColumn("BenefitsVi", "commerce_products");
        migrationBuilder.DropColumn("BenefitsEn", "commerce_products");
        migrationBuilder.DropColumn("NameEn", "commerce_products");
        migrationBuilder.DropColumn("TitleEn", "tour_versions");
        migrationBuilder.DropColumn("DescriptionEn", "tour_versions");
    }
}
