import { httpResource } from '@angular/common/http';
import { Component, signal } from '@angular/core';
import { lastValue } from '../core/live';
import { User } from '../core/models';
import { AddUserDialog } from './add-user-dialog';
import { UserRow } from './user-row';

@Component({
  selector: 'app-users-page',
  imports: [AddUserDialog, UserRow],
  host: { class: 'block' },
  template: `
    @if (users.error(); as error) {
      <div class="notice bad">{{ error.message }}</div>
    }
    @if (shown(); as list) {
      <div class="head">
        <h1 class="grow">Usuarios</h1>
        <button type="button" class="primary" (click)="adding.set(true)">Añadir usuario</button>
      </div>
      <div class="list">
        @for (user of list; track user.id) {
          <app-user-row [user]="user" (changed)="users.reload()" />
        }
      </div>
    }
    @if (adding()) {
      <app-add-user-dialog (saved)="users.reload()" (closed)="adding.set(false)" />
    }
  `,
})
export class UsersPage {
  protected readonly users = httpResource<User[]>(() => '/api/users');
  protected readonly shown = lastValue(this.users);
  protected readonly adding = signal(false);
}
