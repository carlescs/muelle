import { httpResource } from '@angular/common/http';
import { Component, computed, inject } from '@angular/core';
import { RouterLink } from '@angular/router';
import { Api, messageOf } from '../core/api';
import { Live, lastValue } from '../core/live';
import { State } from '../core/models';
import { Session } from '../core/session';
import { Toaster } from '../core/toaster';
import { Action } from '../shared/action';
import { isActive } from '../shared/deployments';
import { StackRow } from './stack-row';

@Component({
  selector: 'app-stacks-page',
  imports: [Action, RouterLink, StackRow],
  host: { class: 'block' },
  template: `
    @if (shown(); as s) {
      <div class="head">
        <h1 class="grow">Stacks</h1>
        @if (session.can('operator') && s.repos.length) {
          <button [appAction]="checkRepos">Buscar cambios</button>
        }
        @if (session.can('admin')) {
          <a class="button" routerLink="/repos">Añadir stacks</a>
        }
      </div>
      @if (s.warning) {
        <div class="notice bad">{{ s.warning }}</div>
      }
      @for (repo of s.repos; track repo.id) {
        @if (repo.lastError) {
          <div class="notice">{{ repo.url }}: {{ repo.lastError }}</div>
        }
      }
      @if (s.stacks.length) {
        <div class="list">
          @for (stack of s.stacks; track stack.name) {
            <app-stack-row [stack]="stack" />
          }
        </div>
      } @else {
        <div class="list empty">
          <h2>Todavía no hay stacks</h2>
          @if (session.can('admin')) {
            <p class="muted">
              Añade un repositorio Git con ficheros compose y elige cuáles quieres gestionar desde
              aquí.
            </p>
            <a class="button" routerLink="/repos">Añadir un repositorio</a>
          } @else {
            <p class="muted">Un administrador tiene que añadirlos.</p>
          }
        </div>
      }
    } @else if (state.error(); as error) {
      <div class="notice bad">{{ error.message }}</div>
    }
  `,
})
export class StacksPage {
  private readonly api = inject(Api);
  private readonly live = inject(Live);
  private readonly toaster = inject(Toaster);
  protected readonly session = inject(Session);

  protected readonly state = httpResource<State>(() => '/api/state');
  protected readonly shown = lastValue(this.state);
  private readonly busy = computed(() => !!this.shown()?.stacks.some((s) => isActive(s.last)));

  constructor() {
    this.live.follow(this.state, () => ['state'], this.busy);
  }

  protected readonly checkRepos = async () => {
    const repos = this.shown()?.repos ?? [];
    const results = await Promise.allSettled(
      repos.map((r) => this.api.post(`/api/repos/${r.id}/check`)),
    );
    const failed = results.find((r) => r.status === 'rejected');
    this.toaster.show(failed ? messageOf(failed.reason) : 'Repositorios comprobados');
    this.live.refresh();
  };
}
