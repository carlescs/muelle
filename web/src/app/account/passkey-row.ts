import { Component, inject, input, output, signal } from '@angular/core';
import { Api } from '../core/api';
import { Passkey } from '../core/models';
import { AgoPipe } from '../shared/ago';
import { ConfirmDialog } from '../shared/confirm-dialog';

@Component({
  selector: 'app-passkey-row',
  imports: [AgoPipe, ConfirmDialog],
  host: { class: 'row grid-cols-[minmax(0,1fr)_auto]' },
  template: `
    @let k = passkey();
    <div class="min-w-0 wrap-anywhere">
      <strong>{{ k.name }}</strong>
      <small>
        Añadida {{ k.createdAt | ago }} ·
        @if (k.lastUsed; as last) {
          usada {{ last | ago }}
        } @else {
          sin usar
        }
      </small>
    </div>
    <button
      type="button"
      class="danger"
      [attr.aria-label]="'Eliminar ' + k.name"
      (click)="removing.set(true)"
    >
      Eliminar
    </button>
    @if (removing()) {
      <app-confirm-dialog
        label="Eliminar"
        [heading]="'¿Eliminar la llave de acceso «' + k.name + '»?'"
        [action]="remove"
        (closed)="removing.set(false)"
        >Dejará de servir para entrar.</app-confirm-dialog
      >
    }
  `,
})
export class PasskeyRow {
  readonly passkey = input.required<Passkey>();
  readonly removed = output<void>();

  private readonly api = inject(Api);
  protected readonly removing = signal(false);

  protected readonly remove = async () => {
    await this.api.delete(`/api/me/passkeys/${this.passkey().id}`);
    this.removed.emit();
  };
}
