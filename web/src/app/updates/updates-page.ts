import { httpResource } from '@angular/common/http';
import { Component, computed, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { Api, messageOf } from '../core/api';
import { Live, lastValue } from '../core/live';
import { Deployment, PullRequest, ServiceUpdate, StackSummary, State } from '../core/models';
import { Session } from '../core/session';
import { Toaster } from '../core/toaster';
import { Action } from '../shared/action';
import { AgoPipe } from '../shared/ago';
import { Deployer, isActive, isUpdating } from '../shared/deployments';
import { UpdateRow } from '../shared/update-row';
import { installable, needsChange, updateCount } from '../shared/updates';
import { UpdateLogs } from './update-logs';
import { UpdateRuns } from './update-runs';

const filters = [
  { id: 'all', name: 'Todas', has: () => true },
  { id: 'direct', name: 'Directas', has: installable },
  { id: 'git', name: 'Necesitan PR', has: needsChange },
] as const;

const keyOf = (stack: string, service: string): string => `${stack}/${service}`;

/** Las imágenes nuevas de todos los stacks, para elegir cuáles se instalan. */
@Component({
  selector: 'app-updates-page',
  imports: [Action, AgoPipe, RouterLink, UpdateLogs, UpdateRow],
  host: { class: 'block' },
  template: `
    @if (shown(); as s) {
      <div class="head">
        <h1 class="grow">Actualizaciones</h1>
        @if (session.can('operator') && s.stacks.length) {
          <button [appAction]="check">
            {{
              checking()
                ? 'Buscando… ' + checking() + ' de ' + s.stacks.length
                : 'Buscar actualizaciones'
            }}
          </button>
        }
      </div>
      @if (problems().length) {
        <div class="notice bad" role="alert">
          @for (problem of problems(); track $index) {
            <div>{{ problem }}</div>
          }
        </div>
      }
      @if (session.can('operator') && deployments().length) {
        <app-update-logs
          [deployments]="deployments()"
          [(picked)]="runs.picked"
          (closed)="runs.clear()"
        />
      } @else if (launched.error(); as error) {
        <div class="notice bad">No se pueden enseñar los registros: {{ error.message }}</div>
      }
      @if (pending().length) {
        <div class="filters" role="group" aria-label="Filtrar actualizaciones">
          @for (f of filters; track f.id) {
            <button type="button" [attr.aria-pressed]="filter() === f" (click)="filter.set(f)">
              {{ f.name }} <span class="muted">{{ count(f.has) }}</span>
            </button>
          }
        </div>
      }
      @if (stacks().length) {
        <div class="list">
          @if (session.can('operator')) {
            <div class="update-head">
              <label class="pick">
                <input
                  type="checkbox"
                  [checked]="all().length && selected().size === all().length"
                  [indeterminate]="selected().size > 0 && selected().size < all().length"
                  [disabled]="!all().length"
                  (change)="toggle(all(), $event)"
                />
                Seleccionar todo
              </label>
            </div>
          }
          @for (stack of stacks(); track stack.name) {
            <div class="update-head">
              <label class="pick">
                @if (session.can('operator')) {
                  @let keys = selectable(stack);
                  @let count = selectedIn(keys);
                  <input
                    type="checkbox"
                    [checked]="count > 0 && count === keys.length"
                    [indeterminate]="count > 0 && count < keys.length"
                    [disabled]="!keys.length"
                    (change)="toggle(keys, $event)"
                  />
                }
                {{ stack.name }}
              </label>
            </div>
            @for (u of stack.updates; track u.service) {
              <app-update-row
                [class.pickable]="session.can('operator')"
                [stack]="stack.name"
                [update]="u"
                [canPropose]="stack.canPropose"
                [pull]="pulls().get(keyOf(stack.name, u.image))"
                (proposed)="proposed(stack.name, u.image, $event)"
              >
                @if (session.can('operator')) {
                  @let key = keyOf(stack.name, u.service);
                  <input
                    type="checkbox"
                    [checked]="selected().has(key)"
                    [disabled]="!all().includes(key)"
                    (change)="toggle([key], $event)"
                  />
                }
                @if (updating(stack, u.service)) {
                  <button type="button" disabled>Actualizando…</button>
                }
              </app-update-row>
            }
          }
        </div>
      } @else {
        <div class="list empty">
          @if (pending().length) {
            <h2>Ninguna con este filtro</h2>
            <p class="muted">
              {{
                filter().id === 'git'
                  ? 'No hay imágenes que necesiten un cambio en Git.'
                  : 'Todas necesitan un cambio en Git.'
              }}
            </p>
          } @else if (!s.stacks.length) {
            <h2>Todavía no hay stacks</h2>
            <p class="muted">Aquí saldrán sus imágenes nuevas.</p>
            <a class="button" routerLink="/">Ir a los stacks</a>
          } @else if (!checked() || unchecked().length) {
            <h2>No se ha encontrado nada nuevo</h2>
            <p class="muted">Pero falta algo por comprobar.</p>
          } @else {
            <h2>Todo está al día</h2>
            <p class="muted">No hay imágenes nuevas en ningún stack.</p>
          }
        </div>
      }
      @if (s.stacks.length) {
        <p class="help">
          @if (checked(); as checked) {
            Comprobado {{ checked | ago }}.
          } @else {
            Hay stacks que aún no se han comprobado.
          }
          @if (unchecked().length) {
            No se ha podido comprobar del todo: {{ unchecked().join(', ') }}.
          }
          @if (session.can('operator') && all().length) {
            Se actualiza solo lo que marques, con el compose del último despliegue correcto: los
            cambios de Git pendientes no se despliegan.
          }
        </p>
      }
      @if (selected().size; as n) {
        <div class="selection">
          <span class="grow">
            <strong>{{ n }}</strong>
            {{ n === 1 ? 'imagen seleccionada' : 'imágenes seleccionadas' }}
          </span>
          <button type="button" class="quiet" (click)="marked.set(empty)">Quitar selección</button>
          <button class="primary" [appAction]="update">Actualizar {{ n }}</button>
        </div>
      }
    } @else if (state.error(); as error) {
      <div class="notice bad">{{ error.message }}</div>
    }
  `,
})
export class UpdatesPage {
  private readonly api = inject(Api);
  private readonly live = inject(Live);
  private readonly deployer = inject(Deployer);
  private readonly toaster = inject(Toaster);
  protected readonly runs = inject(UpdateRuns);
  protected readonly session = inject(Session);
  protected readonly keyOf = keyOf;
  protected readonly empty: ReadonlySet<string> = new Set();

  protected readonly state = httpResource<State>(() => '/api/state');
  protected readonly shown = lastValue(this.state);

  protected readonly launched = httpResource<Deployment[]>(() => {
    const ids = this.runs.ids();
    return ids.length ? { url: '/api/deployments', params: { ids: ids.join() } } : undefined;
  });
  private readonly known = lastValue(this.launched);
  /** Los lanzados desde aquí, sin los que ha sustituido otro posterior también de aquí. */
  protected readonly deployments = computed(() => {
    const ids = this.runs.ids();
    const all = this.known()?.filter((d) => ids.includes(d.id)) ?? [];
    return all.filter(
      (d) => d.status !== 'superseded' || !all.some((x) => x.stack === d.stack && x.id > d.id),
    );
  });

  protected readonly filters = filters;
  protected readonly filter = signal<(typeof filters)[number]>(filters[0]);
  /** Los stacks con imágenes nuevas. */
  protected readonly pending = computed(
    () => this.shown()?.stacks.filter((s) => s.updates.length) ?? [],
  );
  /** Los mismos, solo con las imágenes que pasan el filtro. */
  protected readonly stacks = computed(() => {
    const { has } = this.filter();
    return this.pending()
      .map((s) => ({ ...s, updates: s.updates.filter(has) }))
      .filter((s) => s.updates.length);
  });
  /** Lo que se puede marcar en este momento: lo que oculta el filtro, no. */
  protected readonly all = computed(() => this.stacks().flatMap((s) => this.selectable(s)));
  protected readonly marked = signal(this.empty);
  /** Lo marcado, sin lo que ya no se puede instalar. */
  protected readonly selected = computed(
    () => new Set(this.all().filter((key) => this.marked().has(key))),
  );

  /** La comprobación más antigua, o nada si falta alguna. */
  protected readonly checked = computed(() => {
    const times = this.shown()?.stacks.map((s) => s.updatesChecked ?? '') ?? [];
    return times.sort()[0];
  });
  protected readonly unchecked = computed(
    () =>
      this.shown()?.stacks.flatMap((s) => s.unchecked.map((service) => keyOf(s.name, service))) ??
      [],
  );

  /** Por qué stack va la búsqueda, o cero si no se está buscando. */
  protected readonly checking = signal(0);
  protected readonly problems = signal<readonly string[]>([]);
  /** Los pull requests abiertos desde aquí, por stack e imagen. */
  protected readonly pulls = signal<ReadonlyMap<string, PullRequest>>(new Map());

  constructor() {
    this.live.follow(
      this.state,
      () => ['state'],
      () => !!this.shown()?.stacks.some((s) => isActive(s.last)),
    );
    this.live.follow(
      this.launched,
      () => ['state'],
      () => this.deployments().some(isActive),
    );
  }

  /** Queda alguno de los lanzados desde aquí. Del que aún no se sabe nada, se supone que sí. */
  private unfinished(): boolean {
    return this.runs.ids().some((id) => {
      const d = this.known()?.find((x) => x.id === id);
      return !d || isActive(d);
    });
  }

  protected updating(stack: StackSummary, service: string): boolean {
    const own = this.deployments().filter((d) => d.stack === stack.name);
    return [stack.last, ...own].some((d) => isUpdating(d, service));
  }

  protected count(has: (u: ServiceUpdate) => boolean): number {
    return this.pending().reduce((n, s) => n + s.updates.filter(has).length, 0);
  }

  protected selectable(stack: StackSummary): string[] {
    return stack.updates
      .filter((u) => installable(u) && !this.updating(stack, u.service))
      .map((u) => keyOf(stack.name, u.service));
  }

  protected selectedIn(keys: string[]): number {
    return keys.filter((key) => this.selected().has(key)).length;
  }

  protected toggle(keys: string[], e: Event): void {
    const on = (e.target as HTMLInputElement).checked;
    const now = new Set(this.selected());
    for (const key of keys) {
      if (on) now.add(key);
      else now.delete(key);
    }
    this.marked.set(now);
  }

  protected proposed(stack: string, image: string, pull: PullRequest): void {
    this.pulls.update((now) => new Map(now).set(keyOf(stack, image), pull));
  }

  /** De uno en uno: el servidor tampoco comprueba dos a la vez y la espera cuenta para su límite. */
  protected readonly check = async () => {
    const names = this.shown()?.stacks.map((s) => s.name) ?? [];
    const problems: string[] = [];
    this.problems.set([]);
    try {
      for (const [i, name] of names.entries()) {
        this.checking.set(i + 1);
        try {
          await this.api.post(`/api/stacks/${name}/updates`);
        } catch (e) {
          problems.push(`${name}: ${messageOf(e)}`);
        }
      }
      const state = await this.api.get<State>('/api/state');
      this.state.set(state);
      const count = state.stacks.reduce((n, s) => n + s.updates.length, 0);
      if (!problems.length) this.toaster.show(updateCount(count) || 'No hay imágenes nuevas');
    } finally {
      this.checking.set(0);
      this.problems.set(problems);
    }
  };

  /** Un despliegue por stack, con todos los servicios marcados. */
  protected readonly update = async () => {
    const selected = this.selected();
    const ids: number[] = [];
    const problems: string[] = [];
    this.problems.set([]);
    for (const stack of this.stacks()) {
      const services = stack.updates
        .map((u) => u.service)
        .filter((service) => selected.has(keyOf(stack.name, service)));
      if (!services.length) continue;
      try {
        ids.push(await this.deployer.updateServices(stack.name, services));
        this.marked.update(
          (now) => new Set([...now].filter((key) => !key.startsWith(stack.name + '/'))),
        );
      } catch (e) {
        problems.push(`${stack.name}: ${messageOf(e)}`);
      }
    }
    this.runs.start(ids, this.unfinished());
    this.problems.set(problems);
    window.scrollTo({ top: 0 }); // los registros salen arriba
  };
}
