import { Component, inject, input, linkedSignal, output } from '@angular/core';
import { FormField, FormRoot, disabled, form, required } from '@angular/forms/signals';
import { Api } from '../core/api';
import { NotificationSettings } from '../core/models';
import { Toaster } from '../core/toaster';
import { Field } from '../shared/field';
import { submission } from '../shared/submission';
import { httpUrl } from '../shared/validators';

@Component({
  selector: 'app-notifications-form',
  imports: [Field, FormField, FormRoot],
  template: `
    <form [formRoot]="form">
      <label class="check">
        <input type="checkbox" [formField]="form.enabled" />
        <span>Enviar avisos</span>
      </label>
      <div class="fields">
        <app-field label="Dirección">
          <input
            type="url"
            autocomplete="off"
            spellcheck="false"
            [placeholder]="
              form.format().value() === 'ntfy'
                ? 'https://ntfy.sh/mi-tema'
                : 'https://ejemplo.com/avisos'
            "
            [formField]="form.url"
          />
        </app-field>
        <app-field label="Formato">
          <select [formField]="form.format">
            <option value="ntfy">ntfy</option>
            <option value="webhook">Webhook (JSON)</option>
          </select>
        </app-field>
      </div>
      <app-field
        label="Cabeceras"
        hint="Opcionales, una por línea, para un servidor que pida credenciales. No se vuelven a mostrar."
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
      <label class="check">
        <input type="checkbox" [formField]="form.deployments" />
        <span
          >Despliegues
          <small>Los que fallan o se interrumpen, y el primero correcto después.</small></span
        >
      </label>
      <label class="check">
        <input type="checkbox" [formField]="form.containers" />
        <span
          >Contenedores
          <small>Los que llevan dos minutos sin funcionar, y cuando se recuperan.</small></span
        >
      </label>
      <label class="check">
        <input type="checkbox" [formField]="form.updates" />
        <span>Imágenes nuevas <small>Una vez por cada novedad.</small></span>
      </label>
      @if (sending.error(); as error) {
        <div class="notice bad" role="alert">{{ error }}</div>
      }
      <button type="submit" class="primary" [disabled]="form().submitting()">Guardar</button>
    </form>
  `,
})
export class NotificationsForm {
  readonly settings = input.required<NotificationSettings>();
  readonly saved = output<void>();

  private readonly api = inject(Api);
  private readonly toaster = inject(Toaster);

  private readonly model = linkedSignal(() => {
    const { enabled, ntfy, url, deployments, containers, updates } = this.settings();
    const format = ntfy ? 'ntfy' : 'webhook';
    const headers = { headers: '', removeHeaders: false };
    return { enabled, url, format, ...headers, deployments, containers, updates };
  });
  protected readonly sending = submission(async () => {
    const { format, headers, removeHeaders, ...rest } = this.model();
    const saved = await this.api.put<NotificationSettings>('/api/settings/notifications', {
      ...rest,
      ntfy: format === 'ntfy',
      // null conserva las guardadas.
      headers: removeHeaders ? '' : headers.trim() || null,
    });
    this.toaster.show(resultOf(saved));
    this.saved.emit();
  });
  protected readonly form = form(
    this.model,
    (n) => {
      required(n.url, {
        when: ({ valueOf }) => valueOf(n.enabled),
        message: 'Rellena este campo.',
      });
      httpUrl(n.url);
      disabled(n.headers, ({ valueOf }) => valueOf(n.removeHeaders));
    },
    this.sending,
  );
}

function resultOf({ enabled, problem }: NotificationSettings): string {
  if (!enabled) return 'Avisos desactivados';
  return problem ? 'Guardado, pero el envío falla' : 'Guardado. Debe llegarte un aviso de prueba.';
}
