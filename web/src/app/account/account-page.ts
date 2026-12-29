import { httpResource } from '@angular/common/http';
import { Component, inject, signal } from '@angular/core';
import { lastValue } from '../core/live';
import { Passkey } from '../core/models';
import { Passkeys } from '../core/passkeys';
import { Session } from '../core/session';
import { Action } from '../shared/action';
import { ROLE_NAMES } from '../shared/roles';
import { AddPasskeyDialog } from './add-passkey-dialog';
import { ChangePassword } from './change-password';
import { PasskeyRow } from './passkey-row';

@Component({
  selector: 'app-account-page',
  imports: [Action, AddPasskeyDialog, ChangePassword, PasskeyRow],
  host: { class: 'block' },
  template: `
    @if (session.user(); as me) {
      <div class="head">
        <div>
          <h1>{{ me.username }}</h1>
          <span class="muted">{{ roleNames[me.role] }}</span>
        </div>
        <button class="ml-auto md:hidden" [appAction]="session.logout">Salir</button>
      </div>
      <h2>Llaves de acceso</h2>
      <p class="muted">
        Una llave de acceso (passkey) te deja entrar con la huella, la cara o el PIN de tu
        dispositivo, sin escribir la contraseña.
      </p>
      @if (keys.error(); as error) {
        <div class="notice bad">{{ error.message }}</div>
      }
      @if (shown()?.length) {
        <div class="list mb-3">
          @for (key of shown(); track key.id) {
            <app-passkey-row [passkey]="key" (removed)="keys.reload()" />
          }
        </div>
      }
      @if (passkeys.supported) {
        <button type="button" (click)="adding.set(true)">Añadir llave de acceso</button>
      } @else {
        <p class="help">Este navegador no permite añadirlas.</p>
      }
      <h2>Cambiar contraseña</h2>
      <app-change-password [username]="me.username" />
    }
    @if (adding()) {
      <app-add-passkey-dialog (added)="keys.reload()" (closed)="adding.set(false)" />
    }
  `,
})
export class AccountPage {
  protected readonly session = inject(Session);
  protected readonly passkeys = inject(Passkeys);
  protected readonly roleNames = ROLE_NAMES;

  protected readonly keys = httpResource<Passkey[]>(() => '/api/me/passkeys');
  protected readonly shown = lastValue(this.keys);
  protected readonly adding = signal(false);
}
