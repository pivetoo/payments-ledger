using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PaymentsLedger.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRefunds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_payments_refunded_amount",
                table: "payments");

            migrationBuilder.AddColumn<long>(
                name: "refund_reserved_amount",
                table: "payments",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.CreateTable(
                name: "refunds",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    payment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    amount = table.Column<long>(type: "bigint", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    gateway_reference = table.Column<string>(type: "text", nullable: true),
                    failure_code = table.Column<string>(type: "text", nullable: true),
                    next_check_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    gateway_checks = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_refunds", x => x.id);
                    table.CheckConstraint("ck_refunds_amount", "amount > 0");
                    table.CheckConstraint("ck_refunds_status", "status IN ('pending', 'processing', 'succeeded', 'failed')");
                    table.ForeignKey(
                        name: "fk_refunds_payments_payment_id",
                        column: x => x.payment_id,
                        principalTable: "payments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_payments_refunds",
                table: "payments",
                sql: "refunded_amount >= 0 AND refund_reserved_amount >= 0 AND refunded_amount + refund_reserved_amount <= amount");

            migrationBuilder.CreateIndex(
                name: "ix_refunds_next_check_at",
                table: "refunds",
                column: "next_check_at",
                filter: "status = 'processing'");

            migrationBuilder.CreateIndex(
                name: "ix_refunds_payment_id",
                table: "refunds",
                column: "payment_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "refunds");

            migrationBuilder.DropCheckConstraint(
                name: "ck_payments_refunds",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "refund_reserved_amount",
                table: "payments");

            migrationBuilder.AddCheckConstraint(
                name: "ck_payments_refunded_amount",
                table: "payments",
                sql: "refunded_amount BETWEEN 0 AND amount");
        }
    }
}
