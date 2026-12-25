CREATE SCHEMA api_access;

-- UUIDv7 TypeIDs. The 11th and 14th base32 digits contain the version and variant.
CREATE FUNCTION api_access.is_uuid7_suffix(value text) RETURNS boolean
LANGUAGE sql IMMUTABLE STRICT AS $$
    SELECT value COLLATE "C" ~ '^[0-7][0-9a-hjkmnp-tv-z]{9}[ef][0-9a-hjkmnp-tv-z]{2}[89abrstv][0-9a-hjkmnp-tv-z]{12}$'
$$;

CREATE TABLE api_access.integrations (
    integration_id text PRIMARY KEY CHECK (
        starts_with(integration_id, 'integration_') AND
        api_access.is_uuid7_suffix(substr(integration_id, 13))
    ),
    name text NOT NULL CHECK (btrim(name) <> ''),
    kind text NOT NULL CHECK (kind IN ('first-party', 'independent')),
    contacts jsonb NOT NULL CHECK (
        jsonb_typeof(contacts->'primary') = 'string' AND
        coalesce(btrim(contacts->>'primary'), '') <> '' AND
        (NOT contacts ? 'backups' OR jsonb_typeof(contacts->'backups') = 'array')
    ),
    created_at timestamptz NOT NULL DEFAULT now(),
    disabled_at timestamptz
);

CREATE TABLE api_access.keys (
    key_id text PRIMARY KEY CHECK (
        starts_with(key_id, 'api_key_') AND
        api_access.is_uuid7_suffix(substr(key_id, 9))
    ),
    integration_id text NOT NULL REFERENCES api_access.integrations,
    environment text NOT NULL CHECK (environment COLLATE "C" ~ '^[a-z0-9][a-z0-9-]{0,62}$'),
    label text NOT NULL CHECK (btrim(label) <> ''),
    -- Operators can identify and revoke a key without read access to its value.
    fingerprint text UNIQUE NOT NULL CHECK (
        fingerprint = left(encode(sha256(convert_to(key_id, 'UTF8')), 'hex'), 16)
    ),
    created_at timestamptz NOT NULL DEFAULT now(),
    revoked_at timestamptz
);

CREATE VIEW api_access.active_keys AS
SELECT k.environment, k.key_id, k.integration_id, k.fingerprint
FROM api_access.keys k
JOIN api_access.integrations i USING (integration_id)
WHERE k.revoked_at IS NULL AND i.disabled_at IS NULL;
