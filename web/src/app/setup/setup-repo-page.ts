import { Component, inject } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { RepoForm } from '../repos/repo-form';
import { adminOnly } from './admin-only';
import { SetupHead } from './setup-head';

/** Asistente inicial, paso 2. */
@Component({
  selector: 'app-setup-repo-page',
  imports: [RepoForm, RouterLink, SetupHead],
  host: { class: 'setup block' },
  template: `
    <app-setup-head [step]="2" heading="Conecta tu repositorio">
      El repositorio Git que contiene tus ficheros compose.
    </app-setup-head>
    <app-repo-form #repo (saved)="chooseStacks($event)">
      <button type="submit" class="primary" [disabled]="repo.submitting()">Continuar</button>
    </app-repo-form>
    <p><a routerLink="/">Hacerlo más tarde</a></p>
  `,
})
export class SetupRepoPage {
  private readonly router = inject(Router);

  constructor() {
    adminOnly();
  }

  protected chooseStacks(repoId: string): void {
    void this.router.navigate(['/setup/stacks', repoId]);
  }
}
