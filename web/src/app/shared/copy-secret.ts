import { Component, inject, input, signal } from '@angular/core';
import { Toaster } from '../core/toaster';
import { Action } from './action';
import { Dialog } from './dialog';

/** El portapapeles solo existe con HTTPS; en la red local se muestra para copiarlo a mano. */
@Component({
  selector: 'app-copy-secret',
  imports: [Action, Dialog],
  template: `
    <button [appAction]="copy">Copiar secreto</button>
    @if (shown()) {
      <app-dialog #dialog heading="Copiar secreto" (closed)="shown.set(false)">
        <div class="panel">
          <h2>Copiar secreto</h2>
          <label>
            Copia este valor
            <small>Sin HTTPS, el navegador no deja copiarlo automáticamente.</small>
            <input #text class="mono" readonly [value]="value()" (focus)="text.select()" />
          </label>
          <div class="actions">
            <button type="button" (click)="dialog.close()">Cerrar</button>
          </div>
        </div>
      </app-dialog>
    }
  `,
})
export class CopySecret {
  readonly value = input.required<string>();

  private readonly toaster = inject(Toaster);
  protected readonly shown = signal(false);

  protected readonly copy = async () => {
    // Sin HTTPS no está definido, aunque los tipos digan que sí.
    const clipboard = navigator.clipboard as Clipboard | undefined;
    if (!clipboard) {
      this.shown.set(true);
      return;
    }
    await clipboard.writeText(this.value());
    this.toaster.show('Copiado');
  };
}
