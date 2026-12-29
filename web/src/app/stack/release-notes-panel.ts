import { Component, computed, input } from '@angular/core';
import { ReleaseNotes } from '../core/models';
import { AgoPipe } from '../shared/ago';

/** Enseña el Markdown tal cual: lo escribe gente ajena y así no hay HTML que limpiar. */
@Component({
  selector: 'app-release-notes-panel',
  imports: [AgoPipe],
  host: { class: 'notes' },
  template: `
    <p>{{ heading() }}</p>
    @for (r of notes().releases; track r.html_url) {
      <details [open]="$first">
        <summary>
          {{ r.name || r.tag_name }}<small>{{ r.published_at | ago }}</small>
        </summary>
        <div class="notes-body">{{ r.body.trim() || 'Sin descripción.' }}</div>
        <a target="_blank" rel="noreferrer" [href]="r.html_url">Ver en GitHub</a>
      </details>
    }
    <p>
      @if (notes().more) {
        Hay más versiones que no se muestran aquí.
      }
      <a target="_blank" rel="noreferrer" [href]="notes().url">Todas las versiones</a>
    </p>
  `,
})
export class ReleaseNotesPanel {
  readonly notes = input.required<ReleaseNotes>();

  protected readonly heading = computed(() => {
    const { releases, from, to } = this.notes();
    if (!releases.length) return 'El proyecto no publica notas de versión en GitHub.';
    if (!to)
      return 'No se puede relacionar tu imagen con las versiones publicadas. Estas son las últimas:';
    return from === to
      ? `Las dos imágenes son de la versión ${to}:`
      : `Cambios de ${from} a ${to}:`;
  });
}
