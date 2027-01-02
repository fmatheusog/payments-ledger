-- Match the account equality and descending entry cursor without sorting its entire history.
CREATE INDEX entries_account_statement ON ledger.entries (account_id, id DESC);
