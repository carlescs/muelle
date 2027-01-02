import { ServiceUpdate } from '../core/models';

export const hasUpdate = (s: ServiceUpdate): boolean => s.rebuilt || !!s.newerTag;

/** Basta con desplegar; lo demás se cambia en Git. */
export const installable = (s: ServiceUpdate): boolean => s.rebuilt && !s.pinned;

/** Hay algo que solo se consigue cambiando el compose. Una imagen puede tener también algo instalable. */
export const needsChange = (s: ServiceUpdate): boolean => !!s.newerTag || (s.rebuilt && s.pinned);

/** Lo que hay de nuevo, en pocas palabras. */
export function updateSummary(s: ServiceUpdate): string {
  if (s.newerTag) return `versión nueva: ${s.newerTag}`;
  return s.latest && s.latest !== s.version ? `imagen nueva: ${s.latest}` : 'imagen nueva';
}

/** La explicación completa, con lo que hay que hacer. */
export function updateText(s: ServiceUpdate): string[] {
  const out: string[] = [];
  if (s.rebuilt) {
    const to = s.latest && s.latest !== s.version ? ` (${s.latest})` : '';
    const how = s.pinned
      ? 'Cambia el digest en el compose para usarla.'
      : 'Se instala al desplegar.';
    out.push(`Hay una imagen más reciente${to}. ${how}`);
  }
  if (s.newerTag)
    out.push(`Hay una versión más nueva: ${s.newerTag}. Cambia el tag en Git para usarla.`);
  return out;
}

export const updateCount = (n: number): string => {
  if (n === 0) return '';
  return n === 1 ? '1 actualización de imagen' : `${n} actualizaciones de imágenes`;
};
