import { Service, computed, inject, signal } from '@angular/core';
import { Api, messageOf } from './api';
import { Role, User } from './models';
import { Toaster } from './toaster';

const RANK: Record<Role, number> = { viewer: 0, operator: 1, admin: 2 };

/** Quién ha entrado. */
@Service()
export class Session {
  private readonly api = inject(Api);
  private readonly toaster = inject(Toaster);
  private readonly current = signal<User | null | undefined>(undefined);

  /** null si no ha entrado nadie; undefined si aún no se sabe. */
  readonly user = this.current.asReadonly();
  readonly signedIn = computed(() => !!this.current());
  /** Por qué no se ha podido saber quién es. */
  readonly problem = signal('');

  can(role: Role): boolean {
    const user = this.current();
    return !!user && RANK[user.role] >= RANK[role];
  }

  /** Pregunta quién ha entrado. Si no hay sesión, el interceptor llama a expire. */
  async load(): Promise<void> {
    try {
      this.current.set(await this.api.get<User>('/api/me'));
    } catch (e) {
      this.problem.set(messageOf(e));
    }
  }

  expire(): void {
    this.current.set(null);
  }

  readonly logout = async (): Promise<void> => {
    try {
      await this.api.post('/api/logout');
    } catch (e) {
      // Si sigue habiendo usuario, la sesión no había caducado: continúa abierta y hay que decirlo.
      if (this.signedIn()) this.toaster.show('No se ha podido cerrar la sesión: ' + messageOf(e));
      return;
    }
    this.expire();
  };
}
