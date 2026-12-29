import { Component, inject, input, output, signal } from '@angular/core';
import { Api } from '../core/api';
import { FoundStack, Repo } from '../core/models';
import { Action } from '../shared/action';
import { AgoPipe } from '../shared/ago';
import { ConfirmDialog } from '../shared/confirm-dialog';
import { CopySecret } from '../shared/copy-secret';
import { StackPicker } from './stack-picker';
import { TokenDialog } from './token-dialog';

@Component({
  selector: 'app-repo-panel',
  imports: [Action, AgoPipe, ConfirmDialog, CopySecret, StackPicker, TokenDialog],
  host: { class: 'panel block' },
  template: `
    @let r = repo();
    <div class="head">
      <div class="grow">
        <strong class="mono">{{ r.url }}</strong>
        <small class="help"
          >Rama {{ r.branch }} · {{ r.head.slice(0, 7) }} · comprobado
          {{ r.lastCheck | ago }}</small
        >
      </div>
      <button [appAction]="scan">Elegir stacks</button>
      <button type="button" (click)="dialog.set('token')">
        {{ r.hasToken ? 'Cambiar token' : 'Añadir token' }}
      </button>
      <button type="button" class="danger" (click)="dialog.set('remove')">Quitar</button>
    </div>
    @if (r.lastError) {
      <div class="notice bad">{{ r.lastError }}</div>
    }
    @if (found(); as found) {
      <app-stack-picker [repoId]="r.id" [found]="found" />
    }
    <details>
      <summary>Webhook de GitHub (opcional)</summary>
      <p class="help">
        Sin él, los cambios se detectan por sondeo. Para que sea inmediato, crea en GitHub un
        webhook con el evento «push», tipo application/json y estos datos:
      </p>
      <pre>https://&lt;host-de-webhooks&gt;/hooks/repo/{{ r.id }}</pre>
      <app-copy-secret [value]="r.hookSecret" />
    </details>

    @switch (dialog()) {
      @case ('token') {
        <app-token-dialog [repo]="r" (saved)="changed.emit()" (closed)="dialog.set(null)" />
      }
      @case ('remove') {
        <app-confirm-dialog
          heading="¿Quitar este repositorio de Muelle?"
          label="Quitar"
          [action]="remove"
          (closed)="dialog.set(null)"
          >{{ r.url }}</app-confirm-dialog
        >
      }
    }
  `,
})
export class RepoPanel {
  readonly repo = input.required<Repo>();
  readonly changed = output<void>();

  private readonly api = inject(Api);
  protected readonly dialog = signal<'token' | 'remove' | null>(null);
  protected readonly found = signal<FoundStack[] | null>(null);

  protected readonly scan = async () =>
    this.found.set(await this.api.get<FoundStack[]>(`/api/repos/${this.repo().id}/scan`));

  protected readonly remove = async () => {
    await this.api.delete(`/api/repos/${this.repo().id}`);
    this.changed.emit();
  };
}
