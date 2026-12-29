-- Un valor cifrado con la clave en uso, para reconocerla. Vacío: los secretos aún están sin cifrar, y
-- Muelle los cifra al arrancar.
ALTER TABLE meta ADD COLUMN key_check text NOT NULL DEFAULT '';
