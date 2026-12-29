import { Service, signal } from '@angular/core';

/** Las actualizaciones lanzadas desde esta pestaña. No van en la página para no perderlas al salir. */
@Service()
export class UpdateRuns {
  readonly ids = signal<readonly number[]>([]);
  /** El despliegue cuyo registro ha elegido el usuario. Mientras no elija, se sigue el que está en marcha. */
  readonly picked = signal<number | null>(null);

  /** Si las anteriores ya han terminado, las nuevas ocupan su lugar. */
  start(ids: readonly number[], keep: boolean): void {
    if (!ids.length) return;
    this.ids.update((now) => (keep ? [...now, ...ids] : ids));
    this.picked.set(null);
  }

  clear(): void {
    this.ids.set([]);
    this.picked.set(null);
  }
}
