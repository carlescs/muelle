CREATE TABLE notifications (
	single boolean PRIMARY KEY DEFAULT true CHECK (single), -- una sola fila
	enabled boolean NOT NULL DEFAULT false,
	ntfy boolean NOT NULL DEFAULT true,
	url text NOT NULL DEFAULT '',
	headers text NOT NULL DEFAULT '',
	deployments boolean NOT NULL DEFAULT true,
	containers boolean NOT NULL DEFAULT true,
	updates boolean NOT NULL DEFAULT true
);
INSERT INTO notifications DEFAULT VALUES;
-- Las imágenes nuevas de las que ya se ha avisado, para no repetirlo al reiniciar.
ALTER TABLE stacks ADD COLUMN announced text NOT NULL DEFAULT '';
