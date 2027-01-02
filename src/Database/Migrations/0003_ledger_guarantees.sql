-- Check the final set of entries at commit, after all sides have been inserted.
-- The header trigger catches zero actual entries; the entry trigger also closes earlier transactions.
-- Each posting inserts its own entries, at most one per account. The balance triggers in 0002
-- calculate a row before insertion and apply it afterward, so they do not batch multiple postings.
CREATE FUNCTION ledger.check_transaction()
RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    checked_id uuid;
    expected integer;
    actual bigint;
    total numeric;
BEGIN
    IF TG_TABLE_NAME = 'transactions' THEN
        checked_id := NEW.id;
    ELSE
        checked_id := NEW.transaction_id;
    END IF;

    SELECT t.entry_count, count(e.id), coalesce(sum(e.amount), 0)
    INTO STRICT expected, actual, total
    FROM ledger.transactions t
    LEFT JOIN ledger.entries e ON e.transaction_id = t.id
    WHERE t.id = checked_id
    GROUP BY t.id;

    IF actual <> expected THEN
        RAISE check_violation USING CONSTRAINT = 'ledger_entry_count',
            MESSAGE = 'Transaction entry count differs from the declared count';
    END IF;
    IF total <> 0 THEN
        RAISE check_violation USING CONSTRAINT = 'ledger_zero_sum',
            MESSAGE = 'Transaction entries do not sum to zero';
    END IF;
    RETURN NULL;
END;
$$;

CREATE CONSTRAINT TRIGGER transactions_check_entries AFTER INSERT ON ledger.transactions
    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION ledger.check_transaction();
CREATE CONSTRAINT TRIGGER entries_check_transaction AFTER INSERT ON ledger.entries
    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION ledger.check_transaction();

-- Statement triggers protect the owner as well as the app and also cover TRUNCATE.
CREATE FUNCTION ledger.refuse_change()
RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    RAISE object_not_in_prerequisite_state USING MESSAGE = 'Ledger history is append-only';
END;
$$;

CREATE TRIGGER transactions_refuse_change BEFORE UPDATE OR DELETE OR TRUNCATE ON ledger.transactions
    FOR EACH STATEMENT EXECUTE FUNCTION ledger.refuse_change();
CREATE TRIGGER entries_refuse_change BEFORE UPDATE OR DELETE OR TRUNCATE ON ledger.entries
    FOR EACH STATEMENT EXECUTE FUNCTION ledger.refuse_change();

REVOKE EXECUTE ON FUNCTION ledger.check_transaction() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION ledger.refuse_change() FROM PUBLIC;

-- Trigger creation excludes concurrent writes. Fail if the earlier schema already contains invalid history.
DO $$
BEGIN
    IF EXISTS (
        SELECT t.id
        FROM ledger.transactions t
        LEFT JOIN ledger.entries e ON e.transaction_id = t.id
        GROUP BY t.id
        HAVING count(e.id) <> t.entry_count OR coalesce(sum(e.amount), 0) <> 0
    ) THEN
        RAISE check_violation USING MESSAGE = 'Existing ledger history is incomplete or unbalanced';
    END IF;
END;
$$;
