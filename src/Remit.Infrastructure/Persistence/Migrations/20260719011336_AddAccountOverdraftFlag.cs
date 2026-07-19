using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Remit.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAccountOverdraftFlag : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AllowsOverdraft",
                table: "Accounts",
                type: "bit",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AllowsOverdraft",
                table: "Accounts");
        }
    }
}
