CREATE TABLE meta (
	revision bigint NOT NULL,
	next_deployment integer NOT NULL
);
INSERT INTO meta VALUES (0, 0);

CREATE TABLE repos (
	id text PRIMARY KEY,
	url text NOT NULL,
	branch text NOT NULL,
	token text NOT NULL,
	hook_secret text NOT NULL,
	head text NOT NULL,
	last_check timestamptz,
	last_error text NOT NULL,
	UNIQUE (url, branch)
);
CREATE TABLE stacks (
	name text PRIMARY KEY,
	repo_id text NOT NULL REFERENCES repos,
	file text NOT NULL,
	env text NOT NULL,
	tag_var text NOT NULL,
	auto_deploy boolean NOT NULL,
	hook_secret text NOT NULL,
	head_tree text NOT NULL
);
CREATE TABLE deployments (
	id integer PRIMARY KEY,
	stack text NOT NULL REFERENCES stacks ON DELETE CASCADE,
	status text NOT NULL,
	trigger text NOT NULL,
	username text NOT NULL,
	commit_sha text NOT NULL,
	message text NOT NULL,
	tree text NOT NULL,
	tag text NOT NULL,
	rollback_of integer NOT NULL,
	images jsonb NOT NULL,
	error text NOT NULL,
	created_at timestamptz NOT NULL,
	started_at timestamptz,
	finished_at timestamptz
);
CREATE INDEX ON deployments (stack, id);

CREATE TABLE users (
	id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
	username text NOT NULL UNIQUE,
	password_hash text NOT NULL,
	role text NOT NULL CHECK (role IN ('admin', 'operator', 'viewer')),
	disabled boolean NOT NULL DEFAULT false,
	created_at timestamptz NOT NULL DEFAULT now(),
	last_login timestamptz
);
CREATE TABLE sessions (
	token_hash bytea PRIMARY KEY,
	user_id bigint NOT NULL REFERENCES users ON DELETE CASCADE,
	expires_at timestamptz NOT NULL
);
CREATE INDEX ON sessions (user_id);
