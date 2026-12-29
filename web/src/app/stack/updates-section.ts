import { Component, computed, inject, input, linkedSignal, output } from '@angular/core';
import { Api } from '../core/api';
import { Deployment, PullRequest, ServiceUpdate, UpdateCheck } from '../core/models';
import { Session } from '../core/session';
import { Toaster } from '../core/toaster';
import { Action } from '../shared/action';
import { AgoPipe } from '../shared/ago';
import { Deployer, isActive, isUpdating } from '../shared/deployments';
import { UpdateRow } from '../shared/update-row';
import { hasUpdate, installable, updateCount } from '../shared/updates';

/** Las imágenes nuevas de un stack y sus notas de versión. */
@Component({
  selector: 'app-updates-section',
  imports: [Action, AgoPipe, UpdateRow],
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
          <app-update-row
            [stack]="stack()"
            [update]="s"
            [canPropose]="canPropose()"
            [pull]="pulls().get(s.image)"
            (proposed)="proposed(s, $event)"
          >
            @if (session.can('operator') && installable(s)) {
              <button
                [attr.aria-label]="'Actualizar ' + s.service"
                [disabled]="updating(s)"
                [appAction]="() => update(s.service)"
              >
                {{ updating(s) ? 'Actualizando…' : 'Actualizar' }}
              </button>
            }
          </app-update-row>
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
  readonly canPropose = input.required<boolean>();
  readonly deployments = input.required<Deployment[]>();
  readonly checked = output<UpdateCheck>();

  private readonly api = inject(Api);
  private readonly deployer = inject(Deployer);
  private readonly toaster = inject(Toaster);
  protected readonly session = inject(Session);
  protected readonly installable = installable;

  private readonly active = computed(() => this.deployments().filter(isActive));
  protected readonly deployingAll = computed(() => this.active().some((d) => !d.services));

  protected readonly services = computed(
    () => this.updates()?.services.filter((s) => hasUpdate(s) || s.error) ?? [],
  );
  /** Los pull requests abiertos desde aquí, por imagen: uno vale para todos los servicios que la usan. */
  protected readonly pulls = linkedSignal<string, ReadonlyMap<string, PullRequest>>({
    source: this.stack,
    computation: () => new Map(),
  });

  /** Ya está en cola o en marcha. */
  protected updating(s: ServiceUpdate): boolean {
    return this.deployments().some((d) => isUpdating(d, s.service));
  }

  protected async update(service: string): Promise<void> {
    await this.deployer.updateServices(this.stack(), [service]);
    this.toaster.show(`Actualización de ${service} en cola`);
  }

  protected proposed(s: ServiceUpdate, pull: PullRequest): void {
    this.pulls.update((now) => new Map(now).set(s.image, pull));
  }

  protected readonly updateAll = () => this.deployer.deploy(this.stack());

  protected readonly check = async () => {
    const updates = await this.api.post<UpdateCheck>(`/api/stacks/${this.stack()}/updates`);
    this.pulls.set(new Map());
    this.checked.emit(updates);
    const count = updates.services.filter(hasUpdate).length;
    this.toaster.show(updateCount(count) || 'No hay imágenes nuevas');
  };
}
