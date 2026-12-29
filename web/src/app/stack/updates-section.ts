import { Component, computed, inject, input, linkedSignal, output } from '@angular/core';
import { Api } from '../core/api';
import { Deployment, ReleaseNotes, ServiceUpdate, UpdateCheck } from '../core/models';
import { Session } from '../core/session';
import { Toaster } from '../core/toaster';
import { Action } from '../shared/action';
import { AgoPipe } from '../shared/ago';
import { Deployer, isActive } from '../shared/deployments';
import { hasUpdate, installable, updateCount, updateText } from '../shared/updates';
import { ReleaseNotesPanel } from './release-notes-panel';

/** Las imágenes nuevas de un stack y sus notas de versión. */
@Component({
  selector: 'app-updates-section',
  imports: [Action, AgoPipe, ReleaseNotesPanel],
  host: { class: 'block' },
  template: `
    <div class="head section">
      <h2 class="grow">Actualizaciones</h2>
      @if (session.can('operator')) {
        @if (services().some(installable)) {
          <button
            title="Despliega el stack entero, también lo que haya cambiado en Git"
            [disabled]="deployingAll()"
            [appAction]="updateAll"
          >
            Actualizar todo
          </button>
        }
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
              @if (session.can('operator') && installable(s)) {
                <button
                  [attr.aria-label]="'Actualizar ' + s.service"
                  [disabled]="updating(s)"
                  [appAction]="() => update(s.service)"
                >
                  {{ updating(s) ? 'Actualizando…' : 'Actualizar' }}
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
  readonly deployments = input.required<Deployment[]>();
  readonly checked = output<UpdateCheck>();

  private readonly api = inject(Api);
  private readonly deployer = inject(Deployer);
  private readonly toaster = inject(Toaster);
  protected readonly session = inject(Session);
  protected readonly hasUpdate = hasUpdate;
  protected readonly installable = installable;
  protected readonly updateText = updateText;

  private readonly active = computed(() => this.deployments().filter(isActive));
  protected readonly deployingAll = computed(() => this.active().some((d) => !d.services));

  protected readonly services = computed(
    () => this.updates()?.services.filter((s) => hasUpdate(s) || s.error) ?? [],
  );
  /** Las notas abiertas, por servicio. */
  protected readonly notes = linkedSignal<string, ReadonlyMap<string, ReleaseNotes>>({
    source: this.stack,
    computation: () => new Map(),
  });

  /** Ya está en cola o en marcha. */
  protected updating(s: ServiceUpdate): boolean {
    return this.active().some((d) => !d.services || d.services.includes(s.service));
  }

  protected async update(service: string): Promise<void> {
    await this.deployer.updateService(this.stack(), service);
    this.toaster.show(`Actualización de ${service} en cola`);
  }

  protected readonly updateAll = () => this.deployer.deploy(this.stack());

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
