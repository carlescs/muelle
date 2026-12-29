import { Component, computed, inject, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { StackSummary } from '../core/models';
import { Session } from '../core/session';
import { Action } from '../shared/action';
import { AgoPipe } from '../shared/ago';
import { Deployer, isActive, joined, scopeOf, versionOf } from '../shared/deployments';
import { StatusBadge, deploymentStatus } from '../shared/status';
import { installable, updateSummary, updateText } from '../shared/updates';

@Component({
  selector: 'app-stack-row',
  imports: [Action, AgoPipe, RouterLink, StatusBadge],
  host: { class: 'row stack' },
  template: `
    @let s = stack();
    <div>
      <a class="name" [routerLink]="['/stack', s.name]">{{ s.name }}</a>
      <small>{{ s.autoDeploy ? 'Automático desde Git' : 'Manual o CI' }}</small>
    </div>
    <div><app-status [of]="status()" /></div>
    <div class="info">
      @if (s.last; as last) {
        <div class="clip" [title]="message()">{{ message() || '…' }}</div>
        <small>{{ joined(last.finished ?? last.created | ago, details()) }}</small>
      } @else {
        <small>{{ s.file }}</small>
      }
      @if (s.updates.length) {
        <ul class="updates" aria-label="Actualizaciones de imágenes">
          @for (u of s.updates; track u.service) {
            <li
              [title]="
                [u.image, ...updateText(u)].join(
                  '
'
                )
              "
            >
              <strong>{{ u.service }}</strong> {{ updateSummary(u) }}
            </li>
          }
        </ul>
      }
    </div>
    <div class="actions">
      @if (session.can('operator')) {
        <button
          [class.primary]="s.pending || s.drift.length"
          [disabled]="active()"
          [appAction]="deploy"
        >
          {{ updatable() ? 'Actualizar' : 'Desplegar' }}
        </button>
      }
    </div>
  `,
})
export class StackRow {
  readonly stack = input.required<StackSummary>();

  private readonly deployer = inject(Deployer);
  protected readonly session = inject(Session);
  protected readonly joined = joined;
  protected readonly updateSummary = updateSummary;
  protected readonly updateText = updateText;

  protected readonly status = computed(() => deploymentStatus(this.stack().last));
  protected readonly active = computed(() => isActive(this.stack().last));
  protected readonly message = computed(() => {
    const { last } = this.stack();
    return last?.error || last?.message || '';
  });
  protected readonly details = computed(() => {
    const { last, pending, drift } = this.stack();
    return joined(
      last && scopeOf(last),
      last && versionOf(last),
      pending && 'cambios sin desplegar',
      drift.length > 0 && 'cambiado fuera de Muelle',
    );
  });

  /** Desplegar solo cambiaría las imágenes: no hay nada pendiente en Git. */
  protected readonly updatable = computed(
    () => !this.stack().pending && this.stack().updates.some(installable),
  );

  protected readonly deploy = () => this.deployer.deploy(this.stack().name);
}
