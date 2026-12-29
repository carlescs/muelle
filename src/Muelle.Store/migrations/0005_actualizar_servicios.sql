ALTER TABLE deployments ADD COLUMN services text[] NOT NULL DEFAULT '{}';
