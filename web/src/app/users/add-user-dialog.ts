import { Component, inject, output, signal, viewChild } from '@angular/core';
import { FormField, FormRoot, form } from '@angular/forms/signals';
import { Api } from '../core/api';
import { Role } from '../core/models';
import { Toaster } from '../core/toaster';
import { Dialog } from '../shared/dialog';
import { Field } from '../shared/field';
import { ROLES } from '../shared/roles';
import { submission } from '../shared/submission';
import { filled, newPassword } from '../shared/validators';

@Component({
  selector: 'app-add-user-dialog',
  imports: [Dialog, Field, FormField, FormRoot],
  template: `
    <app-dialog heading="Añadir usuario" (closed)="closed.emit()">
      <form [formRoot]="form">
        <h2>Añadir usuario</h2>
        <div class="fields">
          <app-field label="Usuario">
            <input
              autocomplete="off"
              autocapitalize="none"
              spellcheck="false"
              [formField]="form.username"
            />
          </app-field>
          <app-field label="Rol">
            <select [formField]="form.role">
              @for (r of roles; track r[0]) {
                <option [value]="r[0]">{{ r[1] }}</option>
              }
            </select>
          </app-field>
        </div>
        <app-field
          label="Contraseña inicial"
          hint="Al menos 12 caracteres. Podrá cambiarla en su cuenta."
        >
          <input type="password" autocomplete="new-password" [formField]="form.password" />
        </app-field>
        <p class="help">
          Lector: ve el estado y el historial. Operador: además despliega, vuelve atrás y lee los
          registros. Administrador: además gestiona stacks, variables, repositorios y usuarios.
        </p>
        @if (sending.error(); as error) {
          <div class="notice bad" role="alert">{{ error }}</div>
        }
        <div class="actions">
          <button type="submit" class="primary" [disabled]="form().submitting()">Añadir</button>
          <button type="button" (click)="dialog().close()">Cancelar</button>
        </div>
      </form>
    </app-dialog>
  `,
})
export class AddUserDialog {
  readonly saved = output<void>();
  readonly closed = output<void>();

  private readonly api = inject(Api);
  private readonly toaster = inject(Toaster);
  protected readonly dialog = viewChild.required(Dialog);
  protected readonly roles = ROLES;

  private readonly model = signal({ username: '', password: '', role: 'viewer' as Role });
  protected readonly sending = submission(async () => {
    await this.api.post('/api/users', this.model());
    this.toaster.show('Usuario añadido');
    this.saved.emit();
    this.dialog().close();
  });
  protected readonly form = form(
    this.model,
    (user) => {
      filled(user.username);
      newPassword(user.password);
    },
    this.sending,
  );
}
