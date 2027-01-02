-- Los servicios que se sustituyen sin corte aunque su compose no lleve la etiqueta muelle.rolling.
ALTER TABLE stacks ADD COLUMN rolling text[] NOT NULL DEFAULT '{}';
