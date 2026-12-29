import { Component, inject, input, output, signal, viewChild } from '@angular/core';
import { FormField, FormRoot, form, required } from '@angular/forms/signals';
import { Api } from '../core/api';
import { Repo } from '../core/models';
import { Toaster } from '../core/toaster';
import { Dialog } from '../shared/dialog';
import { Field } from '../shared/field';
import { submission } from '../shared/submission';

@Component({
  selector: 'app-token-dialog',
  imports: [Dialog, Field, FormField, FormRoot],
  template: `
    @let title = repo().hasToken ? 'Cambiar token' : 'Añadir token';
    <app-dialog [heading]="title" (closed)="closed.emit()">
      <form [formRoot]="form">
        <h2>{{ title }}</h2>
        <app-field
          label="Nuevo token de acceso"
          [hint]="repo().hasToken ? 'Déjalo vacío para quitarlo.' : undefined"
        >
          <input type="password" autocomplete="off" [formField]="form.token" />
        </app-field>
        @if (sending.error(); as error) {
          <div class="notice bad" role="alert">{{ error }}</div>
        }
        <div class="actions">
          <button type="submit" class="primary" [disabled]="form().submitting()">Guardar</button>
          <button type="button" (click)="dialog().close()">Cancelar</button>
        </div>
      </form>
    </app-dialog>
  `,
})
export class TokenDialog {
  readonly repo = input.required<Repo>();
  readonly saved = output<void>();
  readonly closed = output<void>();

  private readonly api = inject(Api);
  private readonly toaster = inject(Toaster);
  protected readonly dialog = viewChild.required(Dialog);

  private readonly model = signal({ token: '' });
  protected readonly sending = submission(async () => {
    await this.api.put(`/api/repos/${this.repo().id}`, this.model());
    this.toaster.show('Token actualizado');
    this.saved.emit();
    this.dialog().close();
  });
  protected readonly form = form(
    this.model,
    (f) => required(f.token, { when: () => !this.repo().hasToken, message: 'Rellena este campo.' }),
    this.sending,
  );
}
