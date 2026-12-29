import { Component, inject, output, signal, viewChild } from '@angular/core';
import { FormField, FormRoot, form, maxLength } from '@angular/forms/signals';
import { Passkeys } from '../core/passkeys';
import { Toaster } from '../core/toaster';
import { Dialog } from '../shared/dialog';
import { Field } from '../shared/field';
import { submission } from '../shared/submission';
import { filled } from '../shared/validators';

@Component({
  selector: 'app-add-passkey-dialog',
  imports: [Dialog, Field, FormField, FormRoot],
  template: `
    <app-dialog heading="Añadir llave de acceso" (closed)="closed.emit()">
      <form [formRoot]="form">
        <h2>Añadir llave de acceso</h2>
        <app-field label="Nombre" hint="Para reconocerla en esta lista.">
          <input autocomplete="off" placeholder="Móvil, portátil…" [formField]="form.name" />
        </app-field>
        <app-field label="Contraseña actual">
          <input type="password" autocomplete="current-password" [formField]="form.password" />
        </app-field>
        @if (sending.error(); as error) {
          <div class="notice bad" role="alert">{{ error }}</div>
        }
        <div class="actions">
          <button type="submit" class="primary" [disabled]="form().submitting()">Continuar</button>
          <button type="button" (click)="dialog().close()">Cancelar</button>
        </div>
      </form>
    </app-dialog>
  `,
})
export class AddPasskeyDialog {
  readonly added = output<void>();
  readonly closed = output<void>();

  private readonly passkeys = inject(Passkeys);
  private readonly toaster = inject(Toaster);
  protected readonly dialog = viewChild.required(Dialog);

  private readonly model = signal({ name: '', password: '' });
  protected readonly sending = submission(async () => {
    const { name, password } = this.model();
    await this.passkeys.add(name, password);
    this.toaster.show('Llave de acceso añadida');
    this.added.emit();
    this.dialog().close();
  });
  protected readonly form = form(
    this.model,
    (key) => {
      filled(key.name);
      maxLength(key.name, 64, { message: 'Usa como mucho 64 caracteres.' });
      filled(key.password);
    },
    this.sending,
  );
}
