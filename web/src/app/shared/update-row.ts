import { Component, computed, inject, input, linkedSignal, output } from '@angular/core';
import { Api } from '../core/api';
import { PullRequest, ReleaseNotes, ServiceUpdate } from '../core/models';
import { Session } from '../core/session';
import { Toaster } from '../core/toaster';
import { Action } from './action';
import { ReleaseNotesPanel } from './release-notes-panel';
import { hasUpdate, updateText } from './updates';

/**
 * La imagen nueva de un servicio, con sus notas de versión. Quien la usa pone dentro la casilla para
 * elegirla o el botón que la instala.
 */
@Component({
  selector: 'app-update-row',
  imports: [Action, ReleaseNotesPanel],
  host: { class: 'row update' },
  template: `
    @let s = update();
    <label class="pick">
      <ng-content select="input" />
      <span class="min-w-0">
        <strong>{{ s.service }}</strong>
        <small class="mono">{{ s.image }}</small>
      </span>
    </label>
    <div class="info">
      @for (text of texts(); track text) {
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
          [attr.aria-label]="'Novedades de ' + s.service"
          [attr.aria-expanded]="!!notes()"
          [appAction]="toggleNotes"
        >
          Novedades
        </button>
      }
      @if (pull(); as pull) {
        <a class="self-center" target="_blank" rel="noreferrer" [href]="pull.url">
          Ver PR #{{ pull.number }}
        </a>
      } @else if (session.can('operator') && canPropose() && s.newerTag) {
        <button
          title="Propone el cambio de versión en GitHub"
          [attr.aria-label]="'Crear PR para ' + s.service"
          [appAction]="propose"
        >
          Crear PR
        </button>
      }
      <ng-content select="button" />
    </div>
    @if (notes(); as notes) {
      <app-release-notes-panel [notes]="notes" />
    }
  `,
})
export class UpdateRow {
  readonly stack = input.required<string>();
  readonly update = input.required<ServiceUpdate>();
  readonly canPropose = input.required<boolean>();
  /** El que ya se ha abierto para esta imagen. Lo guarda quien la usa: vale para varios servicios. */
  readonly pull = input<PullRequest>();
  readonly proposed = output<PullRequest>();

  private readonly api = inject(Api);
  private readonly toaster = inject(Toaster);
  protected readonly session = inject(Session);
  protected readonly hasUpdate = hasUpdate;
  protected readonly texts = computed(() => updateText(this.update()));

  /** De qué versiones son las notas: si cambian, las que se ven ya no valen. */
  private readonly subject = computed(() => {
    const { service, image, version, latest, newerTag } = this.update();
    return [this.stack(), service, image, version, latest, newerTag].join('\n');
  });
  protected readonly notes = linkedSignal<string, ReleaseNotes | null>({
    source: this.subject,
    computation: () => null,
  });

  protected readonly toggleNotes = async () => {
    if (this.notes()) {
      this.notes.set(null);
      return;
    }
    const subject = this.subject();
    const path = `/api/stacks/${this.stack()}/notes`;
    const notes = await this.api.get<ReleaseNotes>(path, { service: this.update().service });
    if (subject === this.subject()) this.notes.set(notes);
  };

  protected readonly propose = async () => {
    const path = `/api/stacks/${this.stack()}/pull-request`;
    const pull = await this.api.post<PullRequest>(path, { service: this.update().service });
    this.proposed.emit(pull);
    this.toaster.show(`PR #${pull.number} ${pull.existing ? 'ya estaba abierto' : 'creado'}`);
  };
}
