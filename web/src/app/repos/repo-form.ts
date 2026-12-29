import { Component, computed, inject, output, signal } from '@angular/core';
import { FormField, FormRoot, form } from '@angular/forms/signals';
import { Api } from '../core/api';
import { Field } from '../shared/field';
import { submission } from '../shared/submission';
import { filled, httpUrl } from '../shared/validators';

/** Los campos para añadir un repositorio, en el asistente y en su diálogo. Los botones van dentro. */
@Component({
  selector: 'app-repo-form',
  imports: [Field, FormField, FormRoot],
  template: `
    <form [formRoot]="form">
      <ng-content select="h2" />
      <div class="fields">
        <app-field label="URL">
          <input
            type="url"
            placeholder="https://github.com/usuario/stacks"
            [formField]="form.url"
          />
        </app-field>
        <app-field label="Rama"><input [formField]="form.branch" /></app-field>
      </div>
      <app-field
        label="Token de acceso"
        hint="Para repositorios privados. En GitHub, un token «fine-grained» con permiso Contents de solo lectura. Con Contents y Pull requests de lectura y escritura, Muelle también puede crear los PR que actualizan imágenes."
      >
        <input type="password" autocomplete="off" [formField]="form.token" />
      </app-field>
      @if (sending.error(); as error) {
        <div class="notice bad" role="alert">{{ error }}</div>
      }
      <ng-content />
    </form>
  `,
})
export class RepoForm {
  /** El identificador del repositorio nuevo. */
  readonly saved = output<string>();

  private readonly api = inject(Api);
  private readonly model = signal({ url: '', branch: 'main', token: '' });
  protected readonly sending = submission(async () => {
    this.saved.emit((await this.api.post<{ id: string }>('/api/repos', this.model())).id);
  });
  protected readonly form = form(
    this.model,
    (repo) => {
      filled(repo.url);
      httpUrl(repo.url);
      filled(repo.branch);
    },
    this.sending,
  );
  readonly submitting = computed(() => this.form().submitting());
}
