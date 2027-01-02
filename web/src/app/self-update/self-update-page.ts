import { httpResource } from '@angular/common/http';
import { Component, computed, effect, inject, signal } from '@angular/core';
import { Api } from '../core/api';
import { Live, lastValue } from '../core/live';
import { SelfUpdate } from '../core/models';
import { Toaster } from '../core/toaster';
import { Action } from '../shared/action';
import { AgoPipe } from '../shared/ago';
import { ConfirmDialog } from '../shared/confirm-dialog';
import { LogView } from '../shared/log-view';
import { installable, updateSummary } from '../shared/updates';

const URL = '/api/settings/update';

const PHASES = {
  waiting: 'Esperando a que termine el despliegue en curso…',
  preparing: 'Descargando la versión nueva…',
  replacing: 'Sustituyendo Muelle y comprobando que funciona…',
  reverting: 'La versión nueva no funciona. Volviendo a la anterior…',
  done: 'Muelle se ha actualizado',
  failed: 'No se ha podido actualizar',
};

@Component({
  selector: 'app-self-update-page',
  imports: [Action, AgoPipe, ConfirmDialog, LogView],
  host: { class: 'block' },
  template: `
    @if (shown(); as s) {
      <div class="head">
        <h1 class="grow">Muelle</h1>
        <button [appAction]="check" [disabled]="busy()">Buscar actualizaciones</button>
      </div>
      @if (s.problem) {
        <div class="notice">{{ s.problem }}</div>
      } @else if (s.found; as found) {
        <div class="list mb-3">
          <div class="row grid-cols-[minmax(0,1fr)_auto]">
            <div class="min-w-0 wrap-anywhere">
              <strong>{{ found.image }}</strong>
              <small>{{ summary() }}</small>
              @if (found.newerTag) {
                <small
                  >Para usarla, cambia la versión en el compose o el .env de Muelle y aplícalo a
                  mano.</small
                >
              }
              @if (found.error) {
                <small>{{ found.error }}</small>
              }
            </div>
            @if (canUpdate()) {
              <button type="button" class="primary" (click)="confirming.set(true)">
                Actualizar
              </button>
            }
          </div>
        </div>
      }
      @if (s.run; as run) {
        <div role="status">
          <span
            class="status"
            [class.ok]="run.phase === 'done'"
            [class.bad]="run.phase === 'failed'"
            [class.busy]="run.busy"
            >{{ phases[run.phase] }}</span
          >
          @if (run.finished; as finished) {
            <small class="muted ml-2">{{ finished | ago }}</small>
          }
          @if (run.error) {
            <p class="wrap-anywhere">{{ run.error }}</p>
          }
          @if (run.busy && page.error()) {
            <p>Muelle se está reiniciando. Esta página seguirá sola cuando vuelva.</p>
          }
        </div>
        @if (reload()) {
          <p><button type="button" class="primary" (click)="refresh()">Recargar la web</button></p>
        }
        @if (s.log) {
          <pre appLog [chunks]="[s.log]"></pre>
        }
      }
      <p class="help">
        Mientras se actualiza, la web y los webhooks dejan de responder unos segundos y los
        despliegues esperan. Tus stacks siguen en marcha. Si la versión nueva no funciona, Muelle
        vuelve solo a la anterior.
      </p>
    } @else if (page.error(); as error) {
      <div class="notice bad">{{ error.message }}</div>
    }
    @if (confirming()) {
      <app-confirm-dialog
        heading="¿Actualizar Muelle?"
        label="Actualizar"
        [danger]="false"
        [action]="update"
        (closed)="confirming.set(false)"
        >La web dejará de responder unos segundos. Si la versión nueva no funciona, se vuelve a la
        anterior y se pierde lo que cambies en Muelle mientras tanto.</app-confirm-dialog
      >
    }
  `,
})
export class SelfUpdatePage {
  private readonly api = inject(Api);
  private readonly toaster = inject(Toaster);
  protected readonly phases = PHASES;

  protected readonly page = httpResource<SelfUpdate>(() => URL);
  protected readonly shown = lastValue(this.page);
  protected readonly busy = computed(() => !!this.shown()?.run?.busy);
  protected readonly confirming = signal(false);

  protected readonly canUpdate = computed(() => {
    const found = this.shown()?.found;
    return !!found && installable(found) && !this.busy();
  });
  protected readonly summary = computed(() => {
    const found = this.shown()?.found;
    if (!found) return '';
    if (found.rebuilt || found.newerTag) return `Hay una ${updateSummary(found)}`;
    return found.error ? 'No se ha podido comprobar del todo' : 'Está al día';
  });

  /** Esta pestaña ha visto la actualización en marcha: aún tiene la web de la versión anterior. */
  private readonly seen = signal(false);
  protected readonly reload = computed(
    () => this.seen() && !this.busy() && this.shown()?.run?.phase === 'done',
  );

  constructor() {
    inject(Live).follow(
      this.page,
      () => ['self-update'],
      () => this.busy(),
    );
    effect(() => {
      if (this.busy()) this.seen.set(true);
    });
  }

  protected readonly check = async () => {
    const now = await this.api.post<SelfUpdate>(`${URL}/check`);
    this.page.set(now);
    if (now.found && !now.found.error && !installable(now.found) && !now.found.newerTag)
      this.toaster.show('Muelle está al día');
  };

  protected readonly update = async () => {
    this.page.set(await this.api.post<SelfUpdate>(URL));
  };

  protected refresh(): void {
    location.reload();
  }
}
