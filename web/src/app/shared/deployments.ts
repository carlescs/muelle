import { Service, inject } from '@angular/core';
import { Router } from '@angular/router';
import { Api } from '../core/api';
import { Live } from '../core/live';
import { Deployment } from '../core/models';

export const isActive = (d: Deployment | null | undefined): boolean =>
  d?.status === 'queued' || d?.status === 'running';

/** El commit y el tag. */
export const versionOf = (d: Deployment): string => joined(d.commit?.slice(0, 7), d.tag);

/** Une con puntos lo que no esté vacío. */
export const joined = (...parts: (string | undefined | null | false)[]): string =>
  parts.filter(Boolean).join(' · ');

/** Los servicios a los que se limita, o nada si es el stack entero. */
export const scopeOf = (d: Deployment): string =>
  d.services ? `solo ${d.services.join(', ')}` : '';

/** Ese despliegue está en cola o en marcha e incluye el servicio. */
export const isUpdating = (d: Deployment | null, service: string): boolean =>
  !!d && isActive(d) && (!d.services || d.services.includes(service));

@Service()
export class Deployer {
  private readonly api = inject(Api);
  private readonly live = inject(Live);
  private readonly router = inject(Router);

  /** Pide un despliegue y lleva a la página del stack, donde se ve su registro. */
  async deploy(stack: string, options: { rollbackOf?: number } = {}): Promise<void> {
    await this.api.post(`/api/stacks/${stack}/deploy`, options);
    this.live.refresh();
    await this.router.navigate(['/stack', stack]);
  }

  /** Pide actualizar solo esos servicios, sin cambiar de página. Devuelve el número del despliegue. */
  async updateServices(stack: string, services: string[]): Promise<number> {
    const { id } = await this.api.post<{ id: number }>(`/api/stacks/${stack}/deploy`, { services });
    this.live.refresh();
    return id;
  }
}
