import { Component, computed, inject, input, output, signal } from '@angular/core';
import { Api, messageOf } from '../core/api';
import { User } from '../core/models';
import { Session } from '../core/session';
import { Toaster } from '../core/toaster';
import { Action } from '../shared/action';
import { AgoPipe } from '../shared/ago';
import { ConfirmDialog } from '../shared/confirm-dialog';
import { ROLES } from '../shared/roles';
import { StatusBadge } from '../shared/status';
import { PasswordDialog } from './password-dialog';

@Component({
  selector: 'app-user-row',
  imports: [Action, AgoPipe, ConfirmDialog, PasswordDialog, StatusBadge],
  host: { class: 'row user' },
  template: `
    @let u = user();
    <div>
      <strong>{{ u.username }}</strong>
      @if (isMe()) {
        (tú)
      }
      <small>
        @if (u.lastLogin; as last) {
          Último acceso {{ last | ago }}
        } @else {
          Nunca ha entrado
        }
      </small>
    </div>
    <app-status [of]="u.disabled ? ['Desactivado', 'none'] : ['Activo', 'ok']" />
    <div class="info">
      <select #role [attr.aria-label]="'Rol de ' + u.username" (change)="changeRole(role)">
        @for (r of roles; track r[0]) {
          <option [value]="r[0]" [selected]="r[0] === u.role">{{ r[1] }}</option>
        }
      </select>
    </div>
    <div class="actions">
      @if (!isMe()) {
        <button type="button" (click)="dialog.set('password')">Contraseña</button>
        <button [appAction]="toggle">{{ u.disabled ? 'Activar' : 'Desactivar' }}</button>
        <button type="button" class="danger" (click)="dialog.set('remove')">Eliminar</button>
      }
    </div>

    @switch (dialog()) {
      @case ('password') {
        <app-password-dialog [user]="u" (closed)="dialog.set(null)" />
      }
      @case ('remove') {
        <app-confirm-dialog
          label="Eliminar"
          [heading]="'¿Eliminar a ' + u.username + '?'"
          [action]="remove"
          (closed)="dialog.set(null)"
          >Dejará de poder entrar en Muelle.</app-confirm-dialog
        >
      }
    }
  `,
})
export class UserRow {
  readonly user = input.required<User>();
  readonly changed = output<void>();

  private readonly api = inject(Api);
  private readonly session = inject(Session);
  private readonly toaster = inject(Toaster);
  protected readonly roles = ROLES;
  protected readonly isMe = computed(() => this.user().id === this.session.user()?.id);
  protected readonly dialog = signal<'password' | 'remove' | null>(null);

  protected async changeRole(select: HTMLSelectElement): Promise<void> {
    try {
      await this.save({ role: select.value as User['role'] });
    } catch (e) {
      select.value = this.user().role;
      this.toaster.show(messageOf(e));
    }
  }

  protected readonly toggle = () => this.save({ disabled: !this.user().disabled });

  protected readonly remove = async () => {
    await this.api.delete(`/api/users/${this.user().id}`);
    this.changed.emit();
  };

  private async save(change: Partial<User>): Promise<void> {
    const { id, role, disabled } = this.user();
    await this.api.put(`/api/users/${id}`, { role, disabled, ...change });
    if (this.isMe()) await this.session.load(); // puede haberse quitado permisos
    this.changed.emit();
  }
}
