import { httpResource } from '@angular/common/http';
import { Component } from '@angular/core';
import { lastValue } from '../core/live';
import { TelemetrySettings } from '../core/models';
import { TelemetryForm } from './telemetry-form';

@Component({
  selector: 'app-telemetry-page',
  imports: [TelemetryForm],
  host: { class: 'block' },
  template: `
    @if (settings.error(); as error) {
      <div class="notice bad">{{ error.message }}</div>
    }
    @if (shown(); as s) {
      <div class="head"><h1 class="grow">Telemetría</h1></div>
      <p class="muted">
        Envía las trazas, las métricas y el registro de Muelle a un colector de OpenTelemetry.
      </p>
      @if (s.problem) {
        <div class="notice bad">El colector {{ s.problem }}</div>
      }
      <app-telemetry-form [settings]="s" (saved)="settings.reload()" />
    }
  `,
})
export class TelemetryPage {
  protected readonly settings = httpResource<TelemetrySettings>(() => '/api/settings/telemetry');
  protected readonly shown = lastValue(this.settings);
}
