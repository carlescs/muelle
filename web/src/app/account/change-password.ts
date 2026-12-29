import { Component, inject, input, signal } from '@angular/core';
import { FormField, FormRoot, form } from '@angular/forms/signals';
import { Api } from '../core/api';
import { Toaster } from '../core/toaster';
import { Field } from '../shared/field';
import { submission } from '../shared/submission';
import { filled, newPassword } from '../shared/validators';

const EMPTY = { current: '', new: '' };

/** Cambia la contraseña propia. */
@Component({
  selector: 'app-change-password',
  imports: [Field, FormField, FormRoot],
  template: `
    <form [formRoot]="form">
      <!-- Para que el gestor de contraseñas sepa de quién es. -->
      <input hidden readonly autocomplete="username" [value]="username()" />
      <app-field label="Contraseña actual">
        <input type="password" autocomplete="current-password" [formField]="form.current" />
      </app-field>
      <app-field label="Contraseña nueva" hint="Al menos 12 caracteres.">
        <input type="password" autocomplete="new-password" [formField]="form.new" />
      </app-field>
      @if (sending.error(); as error) {
        <div class="notice bad" role="alert">{{ error }}</div>
      }
      <button type="submit" class="primary" [disabled]="form().submitting()">Cambiar</button>
    </form>
  `,
})
export class ChangePassword {
  readonly username = input.required<string>();

  private readonly api = inject(Api);
  private readonly toaster = inject(Toaster);

  private readonly model = signal(EMPTY);
  protected readonly sending = submission(async () => {
    await this.api.put('/api/me/password', this.model());
    this.form().reset(EMPTY);
    this.toaster.show('Contraseña cambiada. Se han cerrado tus otras sesiones.');
  });
  protected readonly form = form(
    this.model,
    (password) => {
      filled(password.current);
      newPassword(password.new);
    },
    this.sending,
  );
}
