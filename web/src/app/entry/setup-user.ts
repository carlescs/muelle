import { Component, afterNextRender, inject, signal } from '@angular/core';
import { FormField, FormRoot, form, validate } from '@angular/forms/signals';
import { Router } from '@angular/router';
import { Api } from '../core/api';
import { Session } from '../core/session';
import { SetupHead } from '../setup/setup-head';
import { Field } from '../shared/field';
import { HttpsNotice } from '../shared/https-notice';
import { submission } from '../shared/submission';
import { filled, newPassword } from '../shared/validators';

/** Asistente inicial, paso 1. */
@Component({
  selector: 'app-setup-user',
  imports: [Field, FormField, FormRoot, HttpsNotice, SetupHead],
  host: { class: 'setup narrow block' },
  template: `
    <app-setup-head [step]="1" heading="Crea tu usuario">
      Será el administrador de Muelle. Después podrás añadir más usuarios.
    </app-setup-head>
    <app-https-notice />
    <form [formRoot]="form">
      <app-field
        label="Contraseña inicial"
        hint="La que pusiste en MUELLE_PASSWORD. Si la dejaste vacía, está en el registro del contenedor: docker logs muelle"
      >
        <input type="password" autocomplete="off" [formField]="form.initial" />
      </app-field>
      <app-field label="Usuario">
        <input
          autocomplete="username"
          autocapitalize="none"
          spellcheck="false"
          [formField]="form.username"
        />
      </app-field>
      <app-field label="Contraseña nueva" hint="Al menos 12 caracteres y distinta de la inicial.">
        <input type="password" autocomplete="new-password" [formField]="form.password" />
      </app-field>
      <app-field label="Repite la contraseña">
        <input type="password" autocomplete="new-password" [formField]="form.again" />
      </app-field>
      @if (sending.error(); as error) {
        <div class="notice bad" role="alert">{{ error }}</div>
      }
      <button type="submit" class="primary" [disabled]="form().submitting()">Crear usuario</button>
    </form>
  `,
})
export class SetupUser {
  private readonly api = inject(Api);
  private readonly session = inject(Session);
  private readonly router = inject(Router);

  private readonly model = signal({ initial: '', username: 'admin', password: '', again: '' });
  protected readonly sending = submission(async () => {
    const { initial, username, password } = this.model();
    await this.api.post('/api/setup', { initial, username, password });
    await this.router.navigateByUrl('/setup/repo');
    await this.session.load();
  });
  protected readonly form = form(
    this.model,
    (user) => {
      filled(user.initial);
      filled(user.username);
      newPassword(user.password);
      filled(user.again);
      validate(user.again, ({ value, valueOf }) =>
        value() === valueOf(user.password)
          ? undefined
          : { kind: 'mismatch', message: 'Las dos contraseñas no coinciden.' },
      );
    },
    this.sending,
  );

  constructor() {
    afterNextRender(() => this.form.initial().focusBoundControl());
  }
}
