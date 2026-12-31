using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PaymentsLedger.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddLedger : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ledger_journals",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    event_type = table.Column<string>(type: "text", nullable: false),
                    source_id = table.Column<Guid>(type: "uuid", nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ledger_journals", x => x.id);
                    table.CheckConstraint("ck_ledger_journals_event_type", "event_type IN ('payment_succeeded', 'payment_settled', 'refund_succeeded', 'refund_settled')");
                });

            migrationBuilder.CreateTable(
                name: "merchants",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    fee_bps = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_merchants", x => x.id);
                    table.CheckConstraint("ck_merchants_fee_bps", "fee_bps BETWEEN 0 AND 10000");
                });

            migrationBuilder.CreateTable(
                name: "ledger_accounts",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "text", nullable: false),
                    type = table.Column<string>(type: "text", nullable: false),
                    merchant_id = table.Column<Guid>(type: "uuid", nullable: true),
                    currency = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ledger_accounts", x => x.id);
                    table.UniqueConstraint("ak_ledger_accounts_id_currency", x => new { x.id, x.currency });
                    table.CheckConstraint("ck_ledger_accounts_code", "code IN ('gateway_receivable', 'cash', 'merchant_payable', 'platform_fee_revenue', 'gateway_fee_expense')");
                    table.CheckConstraint("ck_ledger_accounts_currency", "currency IN ('BRL', 'USD')");
                    table.CheckConstraint("ck_ledger_accounts_merchant", "(code = 'merchant_payable') = (merchant_id IS NOT NULL)");
                    table.CheckConstraint("ck_ledger_accounts_type", "(code, type) IN (('gateway_receivable', 'asset'), ('cash', 'asset'), ('merchant_payable', 'liability'), ('platform_fee_revenue', 'revenue'), ('gateway_fee_expense', 'expense'))");
                    table.ForeignKey(
                        name: "fk_ledger_accounts_merchants_merchant_id",
                        column: x => x.merchant_id,
                        principalTable: "merchants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ledger_entries",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    journal_id = table.Column<Guid>(type: "uuid", nullable: false),
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    direction = table.Column<string>(type: "text", nullable: false),
                    amount = table.Column<long>(type: "bigint", nullable: false),
                    currency = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ledger_entries", x => x.id);
                    table.CheckConstraint("ck_ledger_entries_amount", "amount > 0");
                    table.CheckConstraint("ck_ledger_entries_direction", "direction IN ('debit', 'credit')");
                    table.ForeignKey(
                        name: "fk_ledger_entries_ledger_accounts_account_id_currency",
                        columns: x => new { x.account_id, x.currency },
                        principalTable: "ledger_accounts",
                        principalColumns: new[] { "id", "currency" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_ledger_entries_ledger_journals_journal_id",
                        column: x => x.journal_id,
                        principalTable: "ledger_journals",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_ledger_accounts_code_merchant_id_currency",
                table: "ledger_accounts",
                columns: new[] { "code", "merchant_id", "currency" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_ledger_accounts_merchant_id",
                table: "ledger_accounts",
                column: "merchant_id");

            migrationBuilder.CreateIndex(
                name: "ix_ledger_entries_account_id_currency",
                table: "ledger_entries",
                columns: new[] { "account_id", "currency" });

            migrationBuilder.CreateIndex(
                name: "ix_ledger_entries_journal_id",
                table: "ledger_entries",
                column: "journal_id");

            migrationBuilder.CreateIndex(
                name: "ix_ledger_journals_event_type_source_id",
                table: "ledger_journals",
                columns: new[] { "event_type", "source_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ledger_entries");

            migrationBuilder.DropTable(
                name: "ledger_accounts");

            migrationBuilder.DropTable(
                name: "ledger_journals");

            migrationBuilder.DropTable(
                name: "merchants");
        }
    }
}
