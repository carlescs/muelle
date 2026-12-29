import { httpResource } from '@angular/common/http';
import { Component, inject, signal } from '@angular/core';
import { lastValue } from '../core/live';
import { State } from '../core/models';
import { Toaster } from '../core/toaster';
import { Dialog } from '../shared/dialog';
import { RepoForm } from './repo-form';
import { RepoPanel } from './repo-panel';

@Component({
  selector: 'app-repos-page',
  imports: [Dialog, RepoForm, RepoPanel],
  host: { class: 'block' },
  template: `
    @if (state.error(); as error) {
      <div class="notice bad">{{ error.message }}</div>
    }
    @if (shown(); as state) {
      <div class="head">
        <h1 class="grow">Repositorios</h1>
        <button type="button" class="primary" (click)="adding.set(true)">Añadir repositorio</button>
      </div>
      @for (repo of state.repos; track repo.id) {
        <app-repo-panel [repo]="repo" (changed)="this.state.reload()" />
      } @empty {
        <div class="list empty">
          <h2>Todavía no hay repositorios</h2>
          <p class="muted">Añade el repositorio Git que contiene tus ficheros compose.</p>
        </div>
      }
    }

    @if (adding()) {
      <app-dialog #dialog heading="Añadir repositorio" (closed)="adding.set(false)">
        <app-repo-form #form (saved)="added(); dialog.close()">
          <h2>Añadir repositorio</h2>
          <div class="actions">
            <button type="submit" class="primary" [disabled]="form.submitting()">Añadir</button>
            <button type="button" (click)="dialog.close()">Cancelar</button>
          </div>
        </app-repo-form>
      </app-dialog>
    }
  `,
})
export class ReposPage {
  private readonly toaster = inject(Toaster);
  protected readonly state = httpResource<State>(() => '/api/state');
  protected readonly shown = lastValue(this.state);
  protected readonly adding = signal(false);

  protected added(): void {
    this.toaster.show('Repositorio añadido');
    this.state.reload();
  }
}
