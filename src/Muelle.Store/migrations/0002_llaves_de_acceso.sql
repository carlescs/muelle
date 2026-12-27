CREATE TABLE passkeys (
	id bytea PRIMARY KEY,
	user_id bigint NOT NULL REFERENCES users ON DELETE CASCADE,
	name text NOT NULL,
	public_key bytea NOT NULL,
	transports text[] NOT NULL,
	sign_count bigint NOT NULL,
	backup_eligible boolean NOT NULL,
	created_at timestamptz NOT NULL DEFAULT now(),
	last_used timestamptz
);
CREATE INDEX ON passkeys (user_id);
