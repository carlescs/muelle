import { Component, input } from '@angular/core';

@Component({
  selector: 'app-setup-head',
  host: { class: 'setup-head block' },
  template: `
    <p class="muted">Configuración inicial · paso {{ step() }} de 3</p>
    <h1>{{ heading() }}</h1>
    <p class="muted"><ng-content /></p>
  `,
})
export class SetupHead {
  readonly step = input.required<number>();
  readonly heading = input.required<string>();
}
