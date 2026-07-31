using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccountLedgerService.Infrastructure.Persistence.Migrations;

/// <summary>
/// Makes the ledger append-only AT THE DATABASE LEVEL, and adds the CHECK constraints that
/// restate the domain invariants in SQL.
/// </summary>
/// <remarks>
/// <para>The application already has no code path that updates or deletes a journal entry or a
/// ledger line. This migration makes the guarantee hold for everything the application does not
/// control: a psql session during an incident, a future bad migration, an ORM bug, a compromised
/// credential. "Our code never does that" is not an audit answer; a trigger is.</para>
/// <para>Corrections are made by POSTING A REVERSAL - a new, balanced, compensating entry that
/// points back at the original. History is never rewritten, so a statement reprinted next year
/// matches the one printed today.</para>
/// <para>The CHECK constraints are deliberately redundant with the domain model. Redundant
/// integrity is not waste: the domain protects the normal path, the database protects everything
/// else, and a violation caught by either one is a violation that never reached a customer.</para>
/// </remarks>
public partial class LedgerImmutabilityTriggers : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(@"
CREATE OR REPLACE FUNCTION banking_reject_ledger_mutation()
RETURNS TRIGGER AS $$
BEGIN
    RAISE EXCEPTION
        'Table % is append-only. Post a compensating reversal entry instead of attempting %.',
        TG_TABLE_NAME, TG_OP
        USING ERRCODE = '23514';
END;
$$ LANGUAGE plpgsql;");

        migrationBuilder.Sql(@"
CREATE TRIGGER trg_journal_entries_immutable
BEFORE UPDATE OR DELETE ON journal_entries
FOR EACH ROW EXECUTE FUNCTION banking_reject_ledger_mutation();");

        migrationBuilder.Sql(@"
CREATE TRIGGER trg_ledger_lines_immutable
BEFORE UPDATE OR DELETE ON ledger_lines
FOR EACH ROW EXECUTE FUNCTION banking_reject_ledger_mutation();");

        // A ledger line amount is always strictly positive - the SIGN lives in `direction`.
        migrationBuilder.Sql(@"
ALTER TABLE ledger_lines
    ADD CONSTRAINT ck_ledger_lines_amount_positive CHECK (amount > 0),
    ADD CONSTRAINT ck_ledger_lines_sequence_non_negative CHECK (sequence >= 0);");

        migrationBuilder.Sql(@"
ALTER TABLE accounts
    ADD CONSTRAINT ck_accounts_held_non_negative CHECK (held_amount >= 0),
    ADD CONSTRAINT ck_accounts_overdraft_non_negative CHECK (overdraft_limit >= 0),
    ADD CONSTRAINT ck_accounts_threshold_non_negative CHECK (low_balance_threshold >= 0);");

        migrationBuilder.Sql(@"
ALTER TABLE holds
    ADD CONSTRAINT ck_holds_amount_positive CHECK (amount > 0);");

        // Every transaction touches at least one account, and never the same one twice.
        migrationBuilder.Sql(@"
ALTER TABLE financial_transactions
    ADD CONSTRAINT ck_transactions_amount_positive CHECK (amount > 0),
    ADD CONSTRAINT ck_transactions_has_account
        CHECK (source_account_id IS NOT NULL OR destination_account_id IS NOT NULL),
    ADD CONSTRAINT ck_transactions_not_self
        CHECK (source_account_id IS NULL
            OR destination_account_id IS NULL
            OR source_account_id <> destination_account_id);");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_journal_entries_immutable ON journal_entries;");
        migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_ledger_lines_immutable ON ledger_lines;");
        migrationBuilder.Sql("DROP FUNCTION IF EXISTS banking_reject_ledger_mutation();");
        migrationBuilder.Sql(@"
ALTER TABLE ledger_lines
    DROP CONSTRAINT IF EXISTS ck_ledger_lines_amount_positive,
    DROP CONSTRAINT IF EXISTS ck_ledger_lines_sequence_non_negative;");
        migrationBuilder.Sql(@"
ALTER TABLE accounts
    DROP CONSTRAINT IF EXISTS ck_accounts_held_non_negative,
    DROP CONSTRAINT IF EXISTS ck_accounts_overdraft_non_negative,
    DROP CONSTRAINT IF EXISTS ck_accounts_threshold_non_negative;");
        migrationBuilder.Sql("ALTER TABLE holds DROP CONSTRAINT IF EXISTS ck_holds_amount_positive;");
        migrationBuilder.Sql(@"
ALTER TABLE financial_transactions
    DROP CONSTRAINT IF EXISTS ck_transactions_amount_positive,
    DROP CONSTRAINT IF EXISTS ck_transactions_has_account,
    DROP CONSTRAINT IF EXISTS ck_transactions_not_self;");
    }
}
