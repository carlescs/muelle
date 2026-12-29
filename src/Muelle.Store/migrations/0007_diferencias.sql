-- Cómo quedó cada servicio, para detectar cambios hechos fuera de Muelle.
ALTER TABLE deployments ADD COLUMN deployed jsonb NOT NULL DEFAULT '{}';
