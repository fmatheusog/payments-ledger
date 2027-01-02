-- Bootstrap roles once, before the first owner-run migration. psql quotes passwords as SQL literals.
\getenv owner_password LEDGER_OWNER_PASSWORD
\getenv app_password LEDGER_APP_PASSWORD

BEGIN;

CREATE ROLE ledger_owner LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE PASSWORD :'owner_password';
CREATE ROLE ledger_app LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE PASSWORD :'app_password';

ALTER DATABASE payments_ledger OWNER TO ledger_owner;
REVOKE ALL ON DATABASE payments_ledger FROM PUBLIC;
-- The cluster is dedicated to the ledger. Only its administrator needs maintenance databases.
REVOKE CONNECT, TEMPORARY ON DATABASE postgres, template1 FROM PUBLIC;
GRANT CONNECT ON DATABASE payments_ledger TO ledger_app;

COMMIT;
