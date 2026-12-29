import { Component, inject, input, linkedSignal } from '@angular/core';
import { FormField, FormRoot, applyEach, disabled, form } from '@angular/forms/signals';
import { Router } from '@angular/router';
import { Api } from '../core/api';
import { FoundStack } from '../core/models';
import { submission } from '../shared/submission';

/** Elige qué stacks de un repositorio se gestionan con Muelle y con qué nombre. */
@Component({
  selector: 'app-stack-picker',
  imports: [FormField, FormRoot],
  template: `
    <p class="help">
      El nombre es el proyecto de Docker Compose. Si el stack ya funciona en el NAS, debe coincidir
      con el que tiene allí: con otro nombre, los contenedores chocarían y los volúmenes con nombre
      empezarían vacíos.
    </p>
    @if (found().length) {
      <form class="bare" [formRoot]="form">
        @for (stack of form; track $index) {
          @let f = stack().value();
          <div class="scan">
            <input type="checkbox" [attr.aria-label]="f.file" [formField]="stack.chosen" />
            <div>
              <span class="mono">{{ f.file }}</span>{{ ' '
              }}<small class="muted">{{ note(f) }}</small>
            </div>
            <input
              spellcheck="false"
              [attr.aria-label]="'Nombre de ' + f.file"
              [formField]="stack.name"
            />
          </div>
        }
        @if (sending.error(); as error) {
          <div class="notice bad" role="alert">{{ error }}</div>
        }
        <button type="submit" class="primary" [disabled]="form().submitting()">
          Añadir los marcados
        </button>
      </form>
    } @else {
      <p>No hay ningún compose.yaml ni docker-compose.yml en esta rama.</p>
    }
  `,
})
export class StackPicker {
  readonly repoId = input.required<string>();
  readonly found = input.required<FoundStack[]>();

  private readonly api = inject(Api);
  private readonly router = inject(Router);

  private readonly model = linkedSignal(() => this.found().map((f) => ({ ...f, chosen: f.added })));
  protected readonly sending = submission(async () => {
    const stacks = this.model()
      .filter((s) => s.chosen && !s.added)
      .map((s) => ({ file: s.file, name: s.name.trim() }));
    if (!stacks.length) throw new Error('Marca al menos un stack');
    await this.api.post('/api/stacks', { repoId: this.repoId(), stacks });
    await this.router.navigateByUrl('/');
  });
  protected readonly form = form(
    this.model,
    (stacks) =>
      applyEach(stacks, (stack) => {
        disabled(stack.chosen, ({ valueOf }) => valueOf(stack.added));
        disabled(stack.name, ({ valueOf }) => valueOf(stack.added));
      }),
    this.sending,
  );

  protected note(f: FoundStack): string {
    if (f.added) return 'ya añadido';
    return f.running ? 'ya funciona en el NAS' : '';
  }
}
