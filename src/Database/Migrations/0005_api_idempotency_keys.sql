-- Reserve a request per actor and save the wire response in the same transaction as the money.
CREATE TABLE api.idempotency_keys (
    actor text NOT NULL CHECK (char_length(actor) BETWEEN 1 AND 64),
    key text NOT NULL CHECK (char_length(key) BETWEEN 1 AND 64),
    fingerprint bytea NOT NULL CHECK (octet_length(fingerprint) = 32),
    response_status smallint,
    response_body bytea,
    response_content_type text,
    response_location text,
    PRIMARY KEY (actor, key),
    -- A reservation starts empty. A replay must have the original status, bytes and media type.
    CONSTRAINT idempotency_response_complete CHECK (
        (response_status IS NULL AND response_body IS NULL
            AND response_content_type IS NULL AND response_location IS NULL)
        OR
        (response_status IS NOT NULL AND response_status BETWEEN 200 AND 499
            AND response_body IS NOT NULL AND response_content_type IS NOT NULL)
    )
);

-- The runtime can reserve and finish a key. It cannot change identity or remove past reservations.
GRANT SELECT ON api.idempotency_keys TO ledger_app;
GRANT INSERT (actor, key, fingerprint) ON api.idempotency_keys TO ledger_app;
GRANT UPDATE (response_status, response_body, response_content_type, response_location)
    ON api.idempotency_keys TO ledger_app;
