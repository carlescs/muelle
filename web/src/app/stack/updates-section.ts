import { Component, computed, inject, input, linkedSignal, output } from '@angular/core';
import { Api } from '../core/api';
import { ReleaseNotes, ServiceUpdate, UpdateCheck } from '../core/models';
import { Session } from '../core/session';
import { Toaster } from '../core/toaster';
import { Action } from '../shared/action';
import { AgoPipe } from '../shared/ago';
import { updateCount } from '../shared/deployments';
import { ReleaseNotesPanel } from './release-notes-panel';

const hasUpdate = (s: ServiceUpdate): boolean => s.rebuilt || !!s.newerTag;

export function updateText(s: ServiceUpdate): string[] {
  const out: string[] = [];
  if (s.rebuilt) {
    const to = s.latest && s.latest !== s.version ? ` (${s.latest})` : '';
    const how = s.pinned
      ? 'Cambia el digest en el compose para usarla.'
      : 'Se instala al desplegar.';
    out.push(`Hay una imagen más reciente${to}. ${how}`);
  }
  if (s.newerTag)
    out.push(`Hay una versión más nueva: ${s.newerTag}. Cambia el tag en el compose para usarla.`);
  return out;
}

/** Las imágenes nuevas de un stack y sus notas de versión. */
@Component({
  selector: 'app-updates-section',
  imports: [Action, AgoPipe, ReleaseNotesPanel],
  host: { class: 'block' },
  template: `
    <div class="head section">
      <h2 class="grow">Actualizaciones</h2>
      @if (session.can('operator')) {
        <button [appAction]="check">Buscar actualizaciones</button>
      }
    </div>
    @if (services().length) {
      <div class="list">
        @for (s of services(); track s.service) {
          <div class="row update">
            <div>
              <strong>{{ s.service }}</strong>
              <small class="mono">{{ s.image }}</small>
            </div>
            <div class="info">
              @for (text of updateText(s); track text) {
                <div>{{ text }}</div>
              }
              @if (s.version) {
                <small>En marcha: {{ s.version }}</small>
              }
              @if (s.error) {
                <small>No se ha podido comprobar del todo: {{ s.error }}</small>
              }
            </div>
            <div class="actions">
              @if (hasUpdate(s)) {
                <button
                  class="quiet"
                  [attr.aria-expanded]="notes().has(s.service)"
                  [appAction]="() => toggleNotes(s.service)"
                >
                  Novedades
                </button>
              }
            </div>
            @if (notes().get(s.service); as notes) {
              <app-release-notes-panel [notes]="notes" />
            }
          </div>
        }
      </div>
    }
    <p class="help">
      @if (updates(); as updates) {
        {{ services().length ? 'Comprobado' : 'Sin imágenes nuevas. Comprobado' }}
        {{ updates.checked | ago }}.
      } @else {
        Aún no se ha comprobado.
      }
    </p>
  `,
})
export class UpdatesSection {
  readonly stack = input.required<string>();
  readonly updates = input.required<UpdateCheck | null>();
  readonly checked = output<UpdateCheck>();

  private readonly api = inject(Api);
  private readonly toaster = inject(Toaster);
  protected readonly session = inject(Session);
  protected readonly hasUpdate = hasUpdate;
  protected readonly updateText = updateText;

  protected readonly services = computed(
    () => this.updates()?.services.filter((s) => hasUpdate(s) || s.error) ?? [],
  );
  /** Las notas abiertas, por servicio. */
  protected readonly notes = linkedSignal<string, ReadonlyMap<string, ReleaseNotes>>({
    source: this.stack,
    computation: () => new Map(),
  });

  protected async toggleNotes(service: string): Promise<void> {
    const open = new Map(this.notes());
    if (!open.delete(service)) {
      const path = `/api/stacks/${this.stack()}/notes`;
      const notes = await this.api.get<ReleaseNotes>(path, { service });
      this.notes.update((now) => new Map(now).set(service, notes));
      return;
    }
    this.notes.set(open);
  }

  protected readonly check = async () => {
    const updates = await this.api.post<UpdateCheck>(`/api/stacks/${this.stack()}/updates`);
    this.notes.set(new Map());
    this.checked.emit(updates);
    const count = updates.services.filter(hasUpdate).length;
    this.toaster.show(updateCount(count) || 'No hay imágenes nuevas');
  };
}
