import { httpResource } from '@angular/common/http';
import { Component, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { FoundStack } from '../core/models';
import { StackPicker } from '../repos/stack-picker';
import { adminOnly } from './admin-only';
import { SetupHead } from './setup-head';

/** Asistente inicial, paso 3. */
@Component({
  selector: 'app-setup-stacks-page',
  imports: [RouterLink, SetupHead, StackPicker],
  host: { class: 'setup block' },
  template: `
    <app-setup-head [step]="3" heading="Elige los stacks">
      Añadirlos no despliega nada ni toca los contenedores que ya tengas.
    </app-setup-head>
    @if (found.error(); as error) {
      <div class="notice bad">{{ error.message }}</div>
    } @else if (found.hasValue()) {
      <div class="panel"><app-stack-picker [repoId]="id()" [found]="found.value()" /></div>
    } @else {
      <p class="muted">Buscando ficheros compose…</p>
    }
    <p><a routerLink="/">Elegirlos más tarde</a></p>
  `,
})
export class SetupStacksPage {
  /** De la ruta. */
  readonly id = input.required<string>();
  protected readonly found = httpResource<FoundStack[]>(() => `/api/repos/${this.id()}/scan`);

  constructor() {
    adminOnly();
  }
}
