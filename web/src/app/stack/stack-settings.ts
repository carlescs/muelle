import { Component, computed, inject, input, linkedSignal, untracked } from '@angular/core';
import { FormField, FormRoot, form } from '@angular/forms/signals';
import { Api } from '../core/api';
import { Container, Stack } from '../core/models';
import { Toaster } from '../core/toaster';
import { CopySecret } from '../shared/copy-secret';
import { Field } from '../shared/field';
import { submission } from '../shared/submission';
import { filled } from '../shared/validators';

@Component({
  selector: 'app-stack-settings',
  imports: [CopySecret, Field, FormField, FormRoot],
  host: { class: 'block' },
  template: `
    <h2>Configuración</h2>
    <form [formRoot]="form">
      <label class="check">
        <input type="checkbox" [formField]="form.autoDeploy" />
        <span
          >Desplegar al cambiar en Git
          <small>Solo si cambia algo dentro de la carpeta de este stack.</small></span
        >
      </label>
      <label class="check">
        <input type="checkbox" [formField]="form.autoRollback" />
        <span
          >Volver atrás si falla
          <small
            >Recupera el compose y las imágenes del último despliegue correcto, no los datos: no lo
            actives si la versión anterior no funciona con una base de datos ya migrada.</small
          ></span
        >
      </label>
      <fieldset class="mb-3.5">
        <legend class="font-semibold">Actualizar sin corte</legend>
        <p class="help mt-0 mb-2">
          El contenedor antiguo sigue en marcha hasta que el nuevo supera su healthcheck. Hace falta
          un healthcheck y un proxy delante, sin puertos fijos ni container_name. No lo actives en
          bases de datos ni en nada que no admita dos copias a la vez.
        </p>
        @for (s of services(); track s.name) {
          <label class="check">
            <input
              type="checkbox"
              [checked]="s.rolling"
              [disabled]="s.fixed"
              (change)="toggleRolling(s.name, $event)"
            />
            <span
              >{{ s.name }}
              @if (s.fixed) {
                <small>Lo decide la etiqueta muelle.rolling de su compose.</small>
              } @else if (s.missing) {
                <small>Ahora no tiene ningún contenedor.</small>
              }
            </span>
          </label>
        } @empty {
          <p class="muted">Despliega el stack para elegir sus servicios.</p>
        }
      </fieldset>
      <app-field
        label="Variables de entorno"
        hint="Se añaden al .env del repositorio y tienen prioridad. Se guardan solo en el NAS."
      >
        <textarea
          spellcheck="false"
          autocomplete="off"
          placeholder="POSTGRES_PASSWORD=…"
          [formField]="form.env"
        ></textarea>
      </app-field>
      <app-field
        label="Variable del tag"
        hint="La que recibe la versión enviada por CI, por ejemplo LYDIUS_VERSION."
      >
        <input spellcheck="false" [formField]="form.tagVar" />
      </app-field>
      @if (sending.error(); as error) {
        <div class="notice bad" role="alert">{{ error }}</div>
      }
      <button type="submit" class="primary" [disabled]="form().submitting()">Guardar</button>
    </form>
    <details class="panel">
      <summary>Desplegar desde CI</summary>
      <p class="help">Guarda el secreto en tu CI como MUELLE_TOKEN. El tag es opcional.</p>
      <pre>{{ example() }}</pre>
      <app-copy-secret [value]="stack().hookSecret" />
    </details>
  `,
})
export class StackSettings {
  readonly stack = input.required<Stack>();
  readonly containers = input.required<Container[]>();

  private readonly api = inject(Api);
  private readonly toaster = inject(Toaster);

  /** Solo cambia con el stack: las recargas no deben pisar lo que se esté escribiendo. */
  private readonly model = linkedSignal({
    source: computed(() => this.stack().name), // sin computed, contaría cualquier cambio de stack
    computation: () => {
      const { env, tagVar, autoDeploy, autoRollback, rolling } = untracked(this.stack);
      return { env, tagVar, autoDeploy, autoRollback, rolling };
    },
  });
  protected readonly sending = submission(async () => {
    await this.api.put(`/api/stacks/${this.stack().name}`, this.model());
    this.toaster.show(
      'Guardado. Las variables y los servicios sin corte se aplican en el próximo despliegue.',
    );
  });
  protected readonly form = form(this.model, (stack) => filled(stack.tagVar), this.sending);

  /** Los que tienen contenedores y los ya elegidos, aunque no los tengan. */
  protected readonly services = computed(() => {
    const labels = new Map(this.containers().map((c) => [c.service, c.rolling]));
    const chosen = this.model().rolling;
    const names = [...new Set([...labels.keys(), ...chosen])];
    return names
      .sort((a, b) => a.localeCompare(b))
      .map((name) => {
        const label = labels.get(name);
        return {
          name,
          rolling: label ? label === 'true' : chosen.includes(name),
          fixed: !!label,
          missing: label === undefined,
        };
      });
  });

  protected toggleRolling(service: string, event: Event): void {
    const { checked } = event.target as HTMLInputElement;
    this.model.update((m) => ({
      ...m,
      rolling: [...m.rolling.filter((x) => x !== service), ...(checked ? [service] : [])],
    }));
  }

  protected example(): string {
    return `curl -fsS -X POST https://<host-de-webhooks>/hooks/stack/${this.stack().name} \\
  -H "Authorization: Bearer $MUELLE_TOKEN" \\
  -d '{"tag":"1.2.3"}'`;
  }
}
