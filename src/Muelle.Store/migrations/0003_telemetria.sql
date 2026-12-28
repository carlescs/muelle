CREATE TABLE telemetry (
	single boolean PRIMARY KEY DEFAULT true CHECK (single), -- una sola fila
	enabled boolean NOT NULL DEFAULT false,
	endpoint text NOT NULL DEFAULT '',
	http boolean NOT NULL DEFAULT false,
	headers text NOT NULL DEFAULT ''
);
INSERT INTO telemetry DEFAULT VALUES;
