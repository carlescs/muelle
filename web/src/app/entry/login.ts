import { Component, afterNextRender, inject, signal } from '@angular/core';
import { FormField, FormRoot, form } from '@angular/forms/signals';
import { Api } from '../core/api';
import { Passkeys } from '../core/passkeys';
import { Session } from '../core/session';
import { Action } from '../shared/action';
import { Field } from '../shared/field';
import { HttpsNotice } from '../shared/https-notice';
import { submission } from '../shared/submission';
import { filled } from '../shared/validators';

@Component({
  selector: 'app-login',
  imports: [Action, Field, FormField, FormRoot, HttpsNotice],
  host: { class: 'login' },
  template: `
    <div class="login-head">
      <img src="icon.svg" alt="" />
      <h1>Muelle</h1>
    </div>
    <app-https-notice />
    <form [formRoot]="form">
      <app-field label="Usuario">
        <input
          autocomplete="username"
          autocapitalize="none"
          spellcheck="false"
          [formField]="form.username"
        />
      </app-field>
      <app-field label="Contraseña">
        <input type="password" autocomplete="current-password" [formField]="form.password" />
      </app-field>
      @if (sending.error(); as error) {
        <div class="notice bad" role="alert">{{ error }}</div>
      }
      <button type="submit" class="primary" [disabled]="form().submitting()">Entrar</button>
      @if (passkeys.supported) {
        <div class="or">o</div>
        <button [appAction]="usePasskey">Usar una llave de acceso</button>
      }
    </form>
  `,
})
export class Login {
  private readonly api = inject(Api);
  private readonly session = inject(Session);
  protected readonly passkeys = inject(Passkeys);

  private readonly model = signal({ username: '', password: '' });
  protected readonly sending = submission(async () => {
    await this.api.post('/api/login', this.model());
    await this.session.load();
  });
  protected readonly form = form(
    this.model,
    (login) => {
      filled(login.username);
      filled(login.password);
    },
    this.sending,
  );

  constructor() {
    afterNextRender(() => this.form.username().focusBoundControl());
  }

  protected readonly usePasskey = async () => {
    await this.passkeys.logIn();
    await this.session.load();
  };
}
