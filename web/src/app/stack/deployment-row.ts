import { Component, computed, inject, input, output, signal } from '@angular/core';
import { Deployment } from '../core/models';
import { Session } from '../core/session';
import { AgoPipe } from '../shared/ago';
import { ConfirmDialog } from '../shared/confirm-dialog';
import { Deployer, joined, scopeOf, versionOf } from '../shared/deployments';
import { StatusBadge, deploymentStatus } from '../shared/status';
import { DeploymentLog } from '../shared/deployment-log';

const TRIGGERS: Record<Deployment['trigger'], string> = {
  manual: 'Manual',
  git: 'Cambio en Git',
  ci: 'CI',
  rollback: 'Vuelta atrás',
  'auto-rollback': 'Vuelta atrás automática',
};

@Component({
  selector: 'app-deployment-row',
  imports: [AgoPipe, ConfirmDialog, DeploymentLog, StatusBadge],
  host: { class: 'row deploy' },
  template: `
    @let d = deployment();
    <span class="muted">#{{ d.id }}</span>
    <app-status [of]="status()" />
    <div class="info">
      <div class="clip" [title]="d.message ?? ''">{{ d.message || '…' }}</div>
      <small>{{ origin() }}</small>
      @if (d.error) {
        <small>{{ d.error }}</small>
      }
    </div>
    <small>{{ d.finished ?? d.created | ago }}</small>
    <div class="actions">
      @if (session.can('operator')) {
        @if (d.status === 'success' && !current()) {
          <button type="button" (click)="confirming.set(true)">Volver a este</button>
        }
        @if (d.started) {
          <button
            type="button"
            class="quiet"
            [attr.aria-expanded]="logOpen()"
            (click)="toggleLog.emit()"
          >
            Registro
          </button>
        }
      }
    </div>
    @if (logOpen()) {
      <app-deployment-log class="contents" [id]="d.id" />
    }
    @if (confirming()) {
      <app-confirm-dialog
        label="Volver a este"
        [heading]="'¿Volver ' + stack() + ' al despliegue #' + d.id + '?'"
        [danger]="false"
        [action]="rollBack"
        (closed)="confirming.set(false)"
        >Se usan el compose y las imágenes de entonces. Los datos y las variables de Muelle no
        cambian.</app-confirm-dialog
      >
    }
  `,
})
export class DeploymentRow {
  readonly stack = input.required<string>();
  readonly deployment = input.required<Deployment>();
  /** Es el que está en marcha. */
  readonly current = input.required<boolean>();
  readonly logOpen = input.required<boolean>();
  readonly toggleLog = output<void>();

  private readonly deployer = inject(Deployer);
  protected readonly session = inject(Session);
  protected readonly confirming = signal(false);

  protected readonly status = computed(() => deploymentStatus(this.deployment()));
  protected readonly origin = computed(() => {
    const d = this.deployment();
    const target = d.rollbackOf ? ` a #${d.rollbackOf}` : '';
    const author = d.user ? ` por ${d.user}` : '';
    return joined(TRIGGERS[d.trigger] + target + author, scopeOf(d), versionOf(d));
  });

  protected readonly rollBack = () =>
    this.deployer.deploy(this.stack(), { rollbackOf: this.deployment().id });
}
