import { Component, input, output, signal, viewChild } from '@angular/core';
import { messageOf } from '../core/api';
import { Dialog } from './dialog';

/**
 * Pide confirmación antes de hacer action. El foco empieza en «Cancelar», para que un Intro de más
 * no confirme.
 */
@Component({
  selector: 'app-confirm-dialog',
  imports: [Dialog],
  template: `
    <app-dialog
      role="alertdialog"
      describedBy="confirm-text"
      [heading]="heading()"
      (closed)="closed.emit()"
    >
      <div class="panel">
        <h2>{{ heading() }}</h2>
        <p id="confirm-text"><ng-content /></p>
        @if (error(); as error) {
          <div class="notice bad" role="alert">{{ error }}</div>
        }
        <div class="actions">
          <button
            type="button"
            class="primary"
            [class.danger]="danger()"
            [disabled]="busy()"
            (click)="confirm()"
          >
            {{ label() }}
          </button>
          <button type="button" autofocus (click)="dialog().close()">Cancelar</button>
        </div>
      </div>
    </app-dialog>
  `,
})
export class ConfirmDialog {
  readonly heading = input.required<string>();
  readonly label = input.required<string>();
  readonly danger = input(true);
  readonly action = input.required<() => Promise<unknown>>();
  readonly closed = output<void>();

  protected readonly dialog = viewChild.required(Dialog);
  protected readonly busy = signal(false);
  protected readonly error = signal('');

  protected async confirm(): Promise<void> {
    this.busy.set(true);
    this.error.set('');
    try {
      await this.action()();
      this.dialog().close();
    } catch (e) {
      this.error.set(messageOf(e));
    } finally {
      this.busy.set(false);
    }
  }
}
