using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PaymentsLedger.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOpenOperationIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_refunds_status_created_at",
                table: "refunds",
                columns: new[] { "status", "created_at" },
                filter: "status IN ('pending', 'processing')");

            migrationBuilder.CreateIndex(
                name: "ix_payments_status_created_at",
                table: "payments",
                columns: new[] { "status", "created_at" },
                filter: "status IN ('pending', 'processing')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_refunds_status_created_at",
                table: "refunds");

            migrationBuilder.DropIndex(
                name: "ix_payments_status_created_at",
                table: "payments");
        }
    }
}
