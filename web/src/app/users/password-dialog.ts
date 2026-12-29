import { Component, inject, input, output, signal, viewChild } from '@angular/core';
import { FormField, FormRoot, form } from '@angular/forms/signals';
import { Api } from '../core/api';
import { User } from '../core/models';
import { Toaster } from '../core/toaster';
import { Dialog } from '../shared/dialog';
import { Field } from '../shared/field';
import { submission } from '../shared/submission';
import { newPassword } from '../shared/validators';

/** Cambia la contraseña de otro usuario. */
@Component({
  selector: 'app-password-dialog',
  imports: [Dialog, Field, FormField, FormRoot],
  template: `
    <app-dialog heading="Cambiar contraseña" (closed)="closed.emit()">
      <form [formRoot]="form">
        <h2>Cambiar contraseña</h2>
        <app-field
          [label]="'Nueva contraseña para ' + user().username"
          hint="Al menos 12 caracteres. Se cerrarán sus sesiones y tendrá que volver a crear sus llaves de acceso."
        >
          <input type="password" autocomplete="new-password" [formField]="form.password" />
        </app-field>
        @if (sending.error(); as error) {
          <div class="notice bad" role="alert">{{ error }}</div>
        }
        <div class="actions">
          <button type="submit" class="primary" [disabled]="form().submitting()">Cambiar</button>
          <button type="button" (click)="dialog().close()">Cancelar</button>
        </div>
      </form>
    </app-dialog>
  `,
})
export class PasswordDialog {
  readonly user = input.required<User>();
  readonly closed = output<void>();

  private readonly api = inject(Api);
  private readonly toaster = inject(Toaster);
  protected readonly dialog = viewChild.required(Dialog);

  private readonly model = signal({ password: '' });
  protected readonly sending = submission(async () => {
    const { id, role, disabled } = this.user();
    await this.api.put(`/api/users/${id}`, { role, disabled, ...this.model() });
    this.toaster.show(
      'Contraseña cambiada. Se han cerrado sus sesiones y retirado sus llaves de acceso.',
    );
    this.dialog().close();
  });
  protected readonly form = form(this.model, (f) => newPassword(f.password), this.sending);
}
