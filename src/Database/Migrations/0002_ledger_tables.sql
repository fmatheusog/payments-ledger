-- Store signed whole cents in the range that a JavaScript integer can represent exactly.
CREATE TABLE ledger.accounts (
    id uuid PRIMARY KEY DEFAULT uuidv7(),
    kind text NOT NULL CHECK (kind IN ('customer', 'settlement', 'fees', 'suspense')),
    balance bigint NOT NULL DEFAULT 0 CHECK (balance BETWEEN -9007199254740991 AND 9007199254740991),
    CONSTRAINT customer_balance_nonnegative CHECK (kind <> 'customer' OR balance >= 0)
);

-- The owner can create many customer accounts; each system account has one purpose.
CREATE UNIQUE INDEX accounts_system_kind ON ledger.accounts (kind) WHERE kind <> 'customer';

-- The declared size lets the next migration verify that a transaction is closed at commit.
CREATE TABLE ledger.transactions (
    id uuid PRIMARY KEY DEFAULT uuidv7(),
    kind text NOT NULL CHECK (kind IN ('transfer', 'deposit', 'withdrawal', 'adjustment')),
    entry_count smallint NOT NULL CHECK (entry_count >= 2),
    business_date date NOT NULL,
    external_reference text UNIQUE,
    actor text NOT NULL,
    description text NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now()
);

-- An account appears only once in a transaction. The entry order is allocated by the database.
CREATE TABLE ledger.entries (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    transaction_id uuid NOT NULL REFERENCES ledger.transactions (id),
    account_id uuid NOT NULL REFERENCES ledger.accounts (id),
    amount bigint NOT NULL CHECK (amount <> 0 AND amount BETWEEN -9007199254740991 AND 9007199254740991),
    balance_after bigint NOT NULL,
    UNIQUE (transaction_id, account_id)
);

-- The caller holds these locks through commit. Ordering prevents opposite transfers
-- from taking the same pair in different orders, and foreign keys can still read the keys.
CREATE FUNCTION ledger.lock_accounts(ids uuid[])
RETURNS TABLE (id uuid, kind text, balance bigint)
LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
    SELECT a.id, a.kind, a.balance
    FROM ledger.accounts a
    WHERE a.id = ANY (ids)
    ORDER BY a.id
    FOR NO KEY UPDATE;
$$;

-- Prepare the entry without updating the account: BEFORE INSERT also runs on a conflicting row.
CREATE FUNCTION ledger.fill_balance()
RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    SELECT a.balance + NEW.amount INTO NEW.balance_after
    FROM ledger.accounts a
    WHERE a.id = NEW.account_id
    FOR NO KEY UPDATE;

    IF NOT FOUND THEN
        RAISE foreign_key_violation USING MESSAGE = 'Entry references an unknown account';
    END IF;
    RETURN NEW;
END;
$$;

-- Only a row that exists can change a balance. Refuse a result that disagrees with the entry.
CREATE FUNCTION ledger.apply_entry()
RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    UPDATE ledger.accounts a
    SET balance = a.balance + NEW.amount
    WHERE a.id = NEW.account_id AND a.balance + NEW.amount = NEW.balance_after;

    IF NOT FOUND THEN
        RAISE check_violation USING MESSAGE = 'Entry does not follow the account balance';
    END IF;
    RETURN NULL;
END;
$$;

CREATE TRIGGER entries_fill_balance BEFORE INSERT ON ledger.entries
    FOR EACH ROW EXECUTE FUNCTION ledger.fill_balance();
CREATE TRIGGER entries_apply_balance AFTER INSERT ON ledger.entries
    FOR EACH ROW EXECUTE FUNCTION ledger.apply_entry();

-- The app can submit the business fields. Identifiers, timestamps and balances are controlled here.
GRANT SELECT ON ledger.accounts, ledger.transactions, ledger.entries TO ledger_app;
GRANT INSERT (kind, entry_count, business_date, external_reference, actor, description)
    ON ledger.transactions TO ledger_app;
GRANT INSERT (transaction_id, account_id, amount) ON ledger.entries TO ledger_app;

REVOKE EXECUTE ON FUNCTION ledger.lock_accounts(uuid[]) FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION ledger.fill_balance() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION ledger.apply_entry() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION ledger.lock_accounts(uuid[]) TO ledger_app;
