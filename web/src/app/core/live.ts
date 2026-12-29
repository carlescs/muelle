import {
  DestroyRef,
  Resource,
  Service,
  Signal,
  WritableSignal,
  effect,
  inject,
  linkedSignal,
  signal,
  untracked,
} from '@angular/core';
import { Session } from './session';

const RETRY = 5000;

interface Watcher {
  topics: () => readonly string[];
  stale: WritableSignal<boolean>;
}

/**
 * Tiempo real. El servidor avisa de qué ha cambiado (state, containers:<stack>, log:<id>) y se
 * vuelve a pedir solo eso. Si no hay conexión, por ejemplo porque un proxy no la admite, se sondea.
 */
@Service()
export class Live {
  private readonly session = inject(Session);
  private readonly watchers = new Set<Watcher>();
  private readonly connected = signal(false);
  private readonly visible = signal(!document.hidden);
  private readonly attempt = signal(0);

  constructor() {
    document.addEventListener('visibilitychange', () => {
      this.visible.set(!document.hidden);
      if (!document.hidden) this.refresh();
    });
    // Una pestaña oculta no gasta conexión: con HTTP/1.1 el navegador solo admite 6.
    effect((onCleanup) => {
      this.attempt();
      if (this.session.signedIn() && this.visible()) onCleanup(this.connect());
    });
  }

  /** Vuelve a pedir todo lo que se está mostrando. */
  refresh(): void {
    this.changed('*');
  }

  /**
   * Mantiene al día resource mientras exista quien llama: lo recarga cuando se avisa de alguno de
   * los topics y, por si acaso, cada cierto tiempo, más a menudo si busy. Un aviso que llega
   * durante una carga espera a que termine, porque esa respuesta puede ser anterior al cambio.
   */
  follow(
    resource: Resource<unknown> & { reload(): boolean },
    topics: () => readonly string[],
    busy: () => boolean = () => false,
  ): void {
    const watcher: Watcher = { topics, stale: signal(false) };
    this.watchers.add(watcher);
    inject(DestroyRef).onDestroy(() => this.watchers.delete(watcher));
    effect((onCleanup) => {
      if (!this.visible() || resource.isLoading()) return;
      if (watcher.stale()) {
        watcher.stale.set(false);
        untracked(() => resource.reload());
        return;
      }
      const timer = setTimeout(
        () => watcher.stale.set(true),
        resource.error() ? RETRY : this.delay(busy()),
      );
      onCleanup(() => clearTimeout(timer));
    });
  }

  /** La espera hasta la siguiente comprobación si nadie avisa antes. */
  private delay(busy: boolean): number {
    if (this.connected()) return 60_000;
    return busy ? 2000 : 15_000;
  }

  private changed(...topics: string[]): void {
    for (const w of this.watchers) {
      if (topics.includes('*') || untracked(w.topics).some((t) => topics.includes(t)))
        w.stale.set(true);
    }
  }

  private connect(): () => void {
    let retry: ReturnType<typeof setTimeout> | undefined;
    let closed = false;
    const source = new EventSource('/api/events');
    source.onopen = () => {
      this.connected.set(true);
      this.refresh(); // lo que cambiara sin conexión no se avisó
    };
    source.onmessage = (e: MessageEvent<string>) => this.changed(...JSON.parse(e.data));
    source.onerror = async () => {
      this.connected.set(false);
      if (source.readyState !== EventSource.CLOSED) return; // el navegador reintenta solo
      await this.session.load(); // rechazada: si es por la sesión, esto lleva a la entrada
      if (!closed) retry = setTimeout(() => this.attempt.update((n) => n + 1), RETRY);
    };
    return () => {
      closed = true;
      clearTimeout(retry);
      source.close();
      this.connected.set(false);
    };
  }
}

/**
 * El último valor de resource, también si la recarga ha fallado, para no quitar de la pantalla lo
 * que ya se veía. Se olvida al cambiar key.
 */
export function lastValue<T>(
  resource: Resource<T | undefined>,
  key: () => unknown = () => null,
): Signal<T | undefined> {
  return linkedSignal<{ key: unknown; value: T | undefined }, T | undefined>({
    source: () => ({ key: key(), value: resource.hasValue() ? resource.value() : undefined }),
    computation: (now, previous) =>
      now.value ?? (previous?.source.key === now.key ? previous?.value : undefined),
  }).asReadonly();
}
