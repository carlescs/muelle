import { httpResource } from '@angular/common/http';
import { Component } from '@angular/core';
import { Login } from './login';
import { SetupUser } from './setup-user';

/** Lo que se ve sin sesión: la entrada o, la primera vez, el asistente. */
@Component({
  selector: 'app-entry',
  imports: [Login, SetupUser],
  template: `
    @if (!setup.isLoading()) {
      @if (setup.hasValue() && setup.value().needed) {
        <app-setup-user />
      } @else {
        <app-login />
      }
    }
  `,
})
export class Entry {
  protected readonly setup = httpResource<{ needed: boolean }>(() => '/api/setup/status');
}
