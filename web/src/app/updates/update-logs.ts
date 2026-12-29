import { Component, ElementRef, computed, input, model, output, viewChildren } from '@angular/core';
import { Deployment } from '../core/models';
import { DeploymentLog } from '../shared/deployment-log';
import { isActive } from '../shared/deployments';
import { StatusBadge, deploymentStatus } from '../shared/status';

/** Varios despliegues a la vez, con una pestaña para el registro de cada uno. */
@Component({
  selector: 'app-update-logs',
  imports: [DeploymentLog, StatusBadge],
  host: { class: 'panel mb-6 block' },
  template: `
    <div class="mb-2 flex flex-wrap items-center gap-3">
      <h2 class="m-0 flex-1">{{ heading() }}</h2>
      @if (!active()) {
        <button type="button" class="quiet" (click)="closed.emit()">Ocultar</button>
      }
    </div>
    <div class="tabs" role="tablist" aria-label="Registros" (keydown)="onKey($event)">
      @for (d of deployments(); track d.id) {
        <button
          #tab
          type="button"
          role="tab"
          aria-controls="update-log"
          [id]="'update-tab-' + d.id"
          [attr.aria-selected]="d.id === shown().id"
          [tabIndex]="d.id === shown().id ? 0 : -1"
          (click)="picked.set(d.id)"
        >
          {{ d.stack }}
          <app-status [of]="deploymentStatus(d)" />
        </button>
      }
    </div>
    <!-- Se crea de nuevo para cada despliegue: cada registro empieza por el final. -->
    @for (d of [shown()]; track d.id) {
      <div id="update-log" role="tabpanel" [attr.aria-labelledby]="'update-tab-' + d.id">
        <p class="help mt-2.5 mb-0">
          #{{ d.id }} · {{ d.services ? d.services.join(', ') : 'el stack entero' }}
        </p>
        @if (d.error) {
          <div class="notice bad mt-2.5 mb-0">{{ d.error }}</div>
        }
        <app-deployment-log [id]="d.id" />
      </div>
    }
  `,
})
export class UpdateLogs {
  /** Al menos uno, por orden de creación. */
  readonly deployments = input.required<Deployment[]>();
  readonly picked = model.required<number | null>();
  readonly closed = output<void>();

  protected readonly deploymentStatus = deploymentStatus;
  private readonly tabs = viewChildren<ElementRef<HTMLButtonElement>>('tab');

  protected readonly active = computed(() => this.deployments().some(isActive));
  protected readonly heading = computed(() => {
    const all = this.deployments();
    const failed = all.filter((d) => d.status === 'failed' || d.status === 'interrupted').length;
    if (this.active())
      return `Actualizando · ${all.filter((d) => !isActive(d)).length} de ${all.length} terminadas`;
    if (failed) return `Terminado · ${failed} de ${all.length} con errores`;
    return 'Actualización terminada';
  });

  /** El elegido o, si no, el que está en marcha, el siguiente o el que ha fallado. */
  protected readonly shown = computed(() => {
    const all = this.deployments();
    return (
      all.find((d) => d.id === this.picked()) ??
      all.find((d) => d.status === 'running') ??
      all.find((d) => d.status === 'queued') ??
      all.find((d) => d.status === 'failed' || d.status === 'interrupted') ??
      all[all.length - 1]
    );
  });

  protected onKey(e: KeyboardEvent): void {
    const all = this.deployments();
    const now = all.indexOf(this.shown());
    const to = {
      ArrowLeft: (now + all.length - 1) % all.length,
      ArrowRight: (now + 1) % all.length,
      Home: 0,
      End: all.length - 1,
    }[e.key];
    if (to === undefined) return;
    e.preventDefault();
    this.picked.set(all[to].id);
    this.tabs()[to].nativeElement.focus();
  }
}
