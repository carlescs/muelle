import { Directive, booleanAttribute, computed, inject, input, signal } from '@angular/core';
import { messageOf } from '../core/api';
import { Toaster } from '../core/toaster';

/** Un botón que se desactiva mientras trabaja y muestra el error si lo hay. */
@Directive({
  selector: 'button[appAction]',
  host: { type: 'button', '[disabled]': 'off()', '(click)': 'run()' },
})
export class Action {
  readonly appAction = input.required<() => Promise<unknown>>();
  readonly disabled = input(false, { transform: booleanAttribute });

  private readonly toaster = inject(Toaster);
  private readonly busy = signal(false);
  protected readonly off = computed(() => this.disabled() || this.busy());

  protected async run(): Promise<void> {
    this.busy.set(true);
    try {
      await this.appAction()();
    } catch (e) {
      this.toaster.show(messageOf(e));
    } finally {
      this.busy.set(false);
    }
  }
}
