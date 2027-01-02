-- A fictional wallet identity has one stable lookup code and one backing account.
CREATE TABLE wallet.customers (
    id uuid PRIMARY KEY DEFAULT uuidv7(),
    code text NOT NULL UNIQUE,
    name text NOT NULL,
    account_id uuid NOT NULL UNIQUE REFERENCES ledger.accounts (id)
);

-- The owner prepares customer identities. The application only uses them to look up accounts.
GRANT SELECT ON wallet.customers TO ledger_app;
