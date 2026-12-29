import { Component, computed, inject, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { StackSummary } from '../core/models';
import { Session } from '../core/session';
import { Action } from '../shared/action';
import { AgoPipe } from '../shared/ago';
import { Deployer, isActive, joined, updateCount, versionOf } from '../shared/deployments';
import { StatusBadge, deploymentStatus } from '../shared/status';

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
        <small>{{ joined(s.file, updateCount(s.updates)) }}</small>
      }
    </div>
    <div class="actions">
      @if (session.can('operator')) {
        <button [class.primary]="s.pending" [disabled]="active()" [appAction]="deploy">
          Desplegar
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
  protected readonly updateCount = updateCount;

  protected readonly status = computed(() => deploymentStatus(this.stack().last));
  protected readonly active = computed(() => isActive(this.stack().last));
  protected readonly message = computed(() => {
    const { last } = this.stack();
    return last?.error || last?.message || '';
  });
  protected readonly details = computed(() => {
    const { last, pending, updates } = this.stack();
    return joined(
      last ? versionOf(last) : '',
      pending && 'cambios sin desplegar',
      updateCount(updates),
    );
  });

  protected readonly deploy = () => this.deployer.deploy(this.stack().name);
}
