import { httpResource } from '@angular/common/http';
import { Component } from '@angular/core';
import { lastValue } from '../core/live';
import { NotificationSettings } from '../core/models';
import { NotificationsForm } from './notifications-form';

@Component({
  selector: 'app-notifications-page',
  imports: [NotificationsForm],
  host: { class: 'block' },
  template: `
    @if (settings.error(); as error) {
      <div class="notice bad">{{ error.message }}</div>
    }
    @if (shown(); as s) {
      <div class="head"><h1 class="grow">Avisos</h1></div>
      <p class="muted">
        Muelle te avisa en el móvil, o donde quieras, de lo que pasa cuando no miras esta web.
      </p>
      @if (s.problem) {
        <div class="notice bad">El servidor de avisos {{ s.problem }}</div>
      }
      <app-notifications-form [settings]="s" (saved)="settings.reload()" />
    }
  `,
})
export class NotificationsPage {
  protected readonly settings = httpResource<NotificationSettings>(
    () => '/api/settings/notifications',
  );
  protected readonly shown = lastValue(this.settings);
}
