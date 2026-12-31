using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PaymentsLedger.Infrastructure.Persistence.Migrations
{
    /// <summary>Makes the database itself refuse unbalanced journals and changes to posted records.</summary>
    public partial class EnforceLedgerRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Every function sets search_path with pg_temp last. By default PostgreSQL looks there first, so a
            // temporary table with the same name could hide the real one from the checks.

            // Records which transaction created each journal. The trigger always sets it, so a caller
            // cannot choose the value. Unlike xmin, it is the same inside and outside savepoints.
            migrationBuilder.Sql(
                """
                ALTER TABLE ledger_journals ADD COLUMN created_in_transaction xid8 NOT NULL;

                CREATE FUNCTION ledger_set_journal_transaction() RETURNS trigger LANGUAGE plpgsql
                SET search_path = public, pg_temp AS $$
                BEGIN
                    NEW.created_in_transaction := pg_current_xact_id();
                    RETURN NEW;
                END;
                $$;

                CREATE TRIGGER ledger_journals_set_transaction
                    BEFORE INSERT ON ledger_journals
                    FOR EACH ROW EXECUTE FUNCTION ledger_set_journal_transaction();
                """);

            migrationBuilder.Sql(
                """
                CREATE FUNCTION ledger_reject_late_entry() RETURNS trigger LANGUAGE plpgsql
                SET search_path = public, pg_temp AS $$
                BEGIN
                    IF NOT EXISTS (
                        SELECT 1 FROM ledger_journals
                        WHERE id = NEW.journal_id AND created_in_transaction = pg_current_xact_id()
                    ) THEN
                        RAISE EXCEPTION 'entries can only be added in the transaction that created journal %', NEW.journal_id
                            USING ERRCODE = 'object_not_in_prerequisite_state';
                    END IF;
                    RETURN NEW;
                END;
                $$;

                CREATE TRIGGER ledger_entries_reject_late_entry
                    BEFORE INSERT ON ledger_entries
                    FOR EACH ROW EXECUTE FUNCTION ledger_reject_late_entry();
                """);

            // Deferred to the end of the transaction, because a journal is only complete after its last entry.
            // It also fires on entries: SET CONSTRAINTS can force the journal's own check to run early.
            migrationBuilder.Sql(
                """
                CREATE FUNCTION ledger_check_journal_balance() RETURNS trigger LANGUAGE plpgsql
                SET search_path = public, pg_temp AS $$
                DECLARE
                    checked_journal_id uuid;
                BEGIN
                    IF TG_TABLE_NAME = 'ledger_journals' THEN
                        checked_journal_id := NEW.id;
                    ELSE
                        checked_journal_id := NEW.journal_id;
                    END IF;

                    IF NOT EXISTS (SELECT 1 FROM ledger_entries WHERE journal_id = checked_journal_id) THEN
                        RAISE EXCEPTION 'journal % has no entries', checked_journal_id
                            USING ERRCODE = 'check_violation';
                    END IF;

                    IF EXISTS (
                        SELECT 1 FROM ledger_entries
                        WHERE journal_id = checked_journal_id
                        GROUP BY currency
                        HAVING sum(CASE direction WHEN 'debit' THEN amount ELSE -amount END) <> 0
                    ) THEN
                        RAISE EXCEPTION 'journal % does not balance', checked_journal_id
                            USING ERRCODE = 'check_violation';
                    END IF;

                    RETURN NULL;
                END;
                $$;

                CREATE CONSTRAINT TRIGGER ledger_journals_check_balance
                    AFTER INSERT ON ledger_journals
                    DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW EXECUTE FUNCTION ledger_check_journal_balance();

                CREATE CONSTRAINT TRIGGER ledger_entries_check_balance
                    AFTER INSERT ON ledger_entries
                    DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW EXECUTE FUNCTION ledger_check_journal_balance();
                """);

            migrationBuilder.Sql(
                """
                CREATE FUNCTION ledger_reject_change() RETURNS trigger LANGUAGE plpgsql
                SET search_path = public, pg_temp AS $$
                BEGIN
                    RAISE EXCEPTION '% is append-only: % is not allowed', TG_TABLE_NAME, TG_OP
                        USING ERRCODE = 'object_not_in_prerequisite_state';
                END;
                $$;

                -- Accounts are included because changing one would change the meaning of its posted entries.
                CREATE TRIGGER ledger_accounts_append_only
                    BEFORE UPDATE OR DELETE OR TRUNCATE ON ledger_accounts
                    FOR EACH STATEMENT EXECUTE FUNCTION ledger_reject_change();

                CREATE TRIGGER ledger_journals_append_only
                    BEFORE UPDATE OR DELETE OR TRUNCATE ON ledger_journals
                    FOR EACH STATEMENT EXECUTE FUNCTION ledger_reject_change();

                CREATE TRIGGER ledger_entries_append_only
                    BEFORE UPDATE OR DELETE OR TRUNCATE ON ledger_entries
                    FOR EACH STATEMENT EXECUTE FUNCTION ledger_reject_change();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DROP TRIGGER ledger_entries_append_only ON ledger_entries;
                DROP TRIGGER ledger_journals_append_only ON ledger_journals;
                DROP TRIGGER ledger_accounts_append_only ON ledger_accounts;
                DROP TRIGGER ledger_entries_check_balance ON ledger_entries;
                DROP TRIGGER ledger_journals_check_balance ON ledger_journals;
                DROP TRIGGER ledger_entries_reject_late_entry ON ledger_entries;
                DROP TRIGGER ledger_journals_set_transaction ON ledger_journals;
                DROP FUNCTION ledger_reject_change();
                DROP FUNCTION ledger_check_journal_balance();
                DROP FUNCTION ledger_reject_late_entry();
                DROP FUNCTION ledger_set_journal_transaction();
                ALTER TABLE ledger_journals DROP COLUMN created_in_transaction;
                """);
        }
    }
}
