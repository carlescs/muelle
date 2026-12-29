import { Component, afterRenderEffect, computed, contentChild, input } from '@angular/core';
import { FormField } from '@angular/forms/signals';

let nextId = 0;

/** Un campo de formulario con su etiqueta, su ayuda y su error. */
@Component({
  selector: 'app-field',
  host: { class: 'block' },
  template: `
    <label>
      {{ label() }}
      @if (hint(); as hint) {
        <small>{{ hint }}</small>
      }
      <ng-content />
    </label>
    @if (error(); as error) {
      <p class="field-error" [id]="errorId">{{ error }}</p>
    }
  `,
})
export class Field {
  readonly label = input.required<string>();
  readonly hint = input<string>();

  protected readonly errorId = `field-error-${nextId++}`;
  private readonly control = contentChild.required(FormField);
  protected readonly error = computed(() => {
    const state = this.control().state();
    return state.touched() ? state.errors()[0]?.message : undefined;
  });

  constructor() {
    afterRenderEffect({
      write: () => {
        const { element } = this.control();
        if (this.error()) {
          element.setAttribute('aria-invalid', 'true');
          element.setAttribute('aria-describedby', this.errorId);
        } else {
          element.removeAttribute('aria-invalid');
          element.removeAttribute('aria-describedby');
        }
      },
    });
  }
}
