using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PaymentsLedger.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSettlements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "settlements",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    provider = table.Column<string>(type: "text", nullable: false),
                    file_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    imported_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_settlements", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "settlement_lines",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    settlement_id = table.Column<Guid>(type: "uuid", nullable: false),
                    line_number = table.Column<int>(type: "integer", nullable: false),
                    gateway_reference = table.Column<string>(type: "text", nullable: false),
                    type = table.Column<string>(type: "text", nullable: false),
                    gross_amount = table.Column<long>(type: "bigint", nullable: false),
                    fee_amount = table.Column<long>(type: "bigint", nullable: false),
                    net_amount = table.Column<long>(type: "bigint", nullable: false),
                    currency = table.Column<string>(type: "text", nullable: false),
                    settled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    result = table.Column<string>(type: "text", nullable: false),
                    operation_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_settlement_lines", x => x.id);
                    table.CheckConstraint("ck_settlement_lines_amounts", "gross_amount >= 0 AND fee_amount >= 0");
                    table.CheckConstraint("ck_settlement_lines_currency", "currency IN ('BRL', 'USD')");
                    table.CheckConstraint("ck_settlement_lines_net", "net_amount = CASE type WHEN 'charge' THEN gross_amount - fee_amount ELSE -(gross_amount + fee_amount) END");
                    table.CheckConstraint("ck_settlement_lines_result", "result IN ('matched', 'amount_mismatch', 'missing_in_ledger', 'already_settled')");
                    table.CheckConstraint("ck_settlement_lines_type", "type IN ('charge', 'refund')");
                    table.ForeignKey(
                        name: "fk_settlement_lines_settlements_settlement_id",
                        column: x => x.settlement_id,
                        principalTable: "settlements",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_refunds_gateway_reference",
                table: "refunds",
                column: "gateway_reference");

            migrationBuilder.CreateIndex(
                name: "ix_settlement_lines_gateway_reference",
                table: "settlement_lines",
                column: "gateway_reference",
                filter: "operation_id IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_settlement_lines_operation_id",
                table: "settlement_lines",
                column: "operation_id");

            migrationBuilder.CreateIndex(
                name: "ix_settlement_lines_result",
                table: "settlement_lines",
                column: "result",
                filter: "result = 'missing_in_ledger'");

            migrationBuilder.CreateIndex(
                name: "ix_settlement_lines_settlement_id_line_number",
                table: "settlement_lines",
                columns: new[] { "settlement_id", "line_number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_settlements_file_hash",
                table: "settlements",
                column: "file_hash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "settlement_lines");

            migrationBuilder.DropTable(
                name: "settlements");

            migrationBuilder.DropIndex(
                name: "ix_refunds_gateway_reference",
                table: "refunds");
        }
    }
}
