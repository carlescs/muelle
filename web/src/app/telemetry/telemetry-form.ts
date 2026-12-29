import { Component, inject, input, linkedSignal, output } from '@angular/core';
import { FormField, FormRoot, disabled, form, required } from '@angular/forms/signals';
import { Api } from '../core/api';
import { TelemetrySettings } from '../core/models';
import { Toaster } from '../core/toaster';
import { Field } from '../shared/field';
import { submission } from '../shared/submission';
import { httpUrl } from '../shared/validators';

@Component({
  selector: 'app-telemetry-form',
  imports: [Field, FormField, FormRoot],
  template: `
    <form [formRoot]="form">
      <label class="check">
        <input type="checkbox" [formField]="form.enabled" />
        <span>Enviar telemetría</span>
      </label>
      <div class="fields">
        <app-field label="Dirección del colector">
          <input type="url" placeholder="http://otel-collector:4317" [formField]="form.endpoint" />
        </app-field>
        <app-field label="Protocolo OTLP">
          <select [formField]="form.protocol">
            <option value="grpc">gRPC (puerto 4317)</option>
            <option value="http">HTTP (puerto 4318)</option>
          </select>
        </app-field>
      </div>
      <app-field
        label="Cabeceras"
        hint="Opcionales, una por línea, para un colector que pida credenciales. No se vuelven a mostrar."
      >
        <textarea
          spellcheck="false"
          autocomplete="off"
          [placeholder]="
            settings().hasHeaders
              ? 'Hay cabeceras guardadas. Escribe para sustituirlas.'
              : 'Authorization: Bearer …'
          "
          [formField]="form.headers"
        ></textarea>
      </app-field>
      @if (settings().hasHeaders) {
        <label class="check">
          <input type="checkbox" [formField]="form.removeHeaders" />
          <span>Quitar las cabeceras guardadas</span>
        </label>
      }
      @if (sending.error(); as error) {
        <div class="notice bad" role="alert">{{ error }}</div>
      }
      <button type="submit" class="primary" [disabled]="form().submitting()">Guardar</button>
    </form>
  `,
})
export class TelemetryForm {
  readonly settings = input.required<TelemetrySettings>();
  readonly saved = output<void>();

  private readonly api = inject(Api);
  private readonly toaster = inject(Toaster);

  private readonly model = linkedSignal(() => ({
    enabled: this.settings().enabled,
    endpoint: this.settings().endpoint,
    protocol: this.settings().http ? 'http' : 'grpc',
    headers: '',
    removeHeaders: false,
  }));
  protected readonly sending = submission(async () => {
    const { enabled, endpoint, protocol } = this.model();
    const { problem } = await this.api.put<TelemetrySettings>('/api/settings/telemetry', {
      enabled,
      endpoint,
      http: protocol === 'http',
      headers: this.newHeaders(),
    });
    this.toaster.show(problem ? 'Guardado, pero el envío falla' : 'Telemetría guardada');
    this.saved.emit();
  });
  protected readonly form = form(
    this.model,
    (t) => {
      required(t.endpoint, {
        when: ({ valueOf }) => valueOf(t.enabled),
        message: 'Rellena este campo.',
      });
      httpUrl(t.endpoint);
      disabled(t.headers, ({ valueOf }) => valueOf(t.removeHeaders));
    },
    this.sending,
  );

  /** null conserva las guardadas. */
  private newHeaders(): string | null {
    const { headers, removeHeaders } = this.model();
    return removeHeaders ? '' : headers.trim() || null;
  }
}
