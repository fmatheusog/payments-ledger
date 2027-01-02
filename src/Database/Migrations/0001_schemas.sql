-- Each module owns the placement of its tables. Runtime access to tables is granted by later migrations.
REVOKE ALL ON SCHEMA public FROM PUBLIC;

CREATE SCHEMA ledger;
CREATE SCHEMA wallet;
CREATE SCHEMA reconciliation;
CREATE SCHEMA api;

GRANT USAGE ON SCHEMA ledger, wallet, reconciliation, api TO ledger_app;
