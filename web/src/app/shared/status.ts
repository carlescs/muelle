import { Component, computed, input } from '@angular/core';
import { Container, Deployment, DeploymentStatus } from '../core/models';

type Kind = 'ok' | 'bad' | 'warn' | 'busy' | 'none';
type Label = readonly [text: string, kind: Kind];

const DEPLOYMENT: Record<DeploymentStatus, Label> = {
  queued: ['En cola', 'busy'],
  running: ['Desplegando', 'busy'],
  success: ['Desplegado', 'ok'],
  failed: ['Falló', 'bad'],
  interrupted: ['Interrumpido', 'warn'],
  superseded: ['Sustituido', 'none'],
};

export const deploymentStatus = (d: Deployment | null): Label =>
  d ? DEPLOYMENT[d.status] : ['Sin desplegar', 'none'];

export function containerStatus(c: Container): Label {
  if (c.state === 'exited' && c.exitCode === 0) return ['Terminado', 'none'];
  if (c.state === 'restarting') return ['Reiniciándose', 'bad'];
  if (c.state !== 'running') return [`Parado (${c.exitCode})`, 'bad'];
  if (c.health === 'unhealthy') return ['No responde', 'bad'];
  if (c.health === 'starting') return ['Arrancando', 'busy'];
  return [c.health ? 'Sano' : 'En marcha', 'ok'];
}

/** Un estado con su color. */
@Component({
  selector: 'app-status',
  host: { '[class]': 'classes()' },
  template: `{{ of()[0] }}`,
})
export class StatusBadge {
  readonly of = input.required<Label>();
  protected readonly classes = computed(() => `status ${this.of()[1]}`);
}
