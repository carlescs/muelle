import { httpResource } from '@angular/common/http';
import { Component, inject, linkedSignal, signal } from '@angular/core';
import { FormField, FormRoot, form } from '@angular/forms/signals';
import { Api } from '../core/api';
import { lastValue } from '../core/live';
import { Toaster } from '../core/toaster';
import { ConfirmDialog } from '../shared/confirm-dialog';
import { Field } from '../shared/field';
import { submission } from '../shared/submission';
import { filled } from '../shared/validators';

@Component({
  selector: 'app-registry-page',
  imports: [ConfirmDialog, Field, FormField, FormRoot],
  host: { class: 'block' },
  template: `
    @if (registry.error(); as error) {
      <div class="notice bad">{{ error.message }}</div>
    }
    @if (shown(); as r) {
      <div class="head"><h1 class="grow">Imágenes privadas</h1></div>
      <p class="muted">
        Inicia sesión en GitHub Container Registry para descargar tus imágenes privadas de ghcr.io y
        buscar sus actualizaciones.
      </p>
      @if (r.username) {
        <div class="list mb-3">
          <div class="row grid-cols-[minmax(0,1fr)_auto]">
            <div class="min-w-0 wrap-anywhere">
              <strong>{{ r.username }}</strong>
              <small>Sesión iniciada en ghcr.io</small>
            </div>
            <button type="button" class="danger" (click)="closing.set(true)">Cerrar sesión</button>
          </div>
        </div>
      }
      <form [formRoot]="form">
        <app-field label="Usuario de GitHub">
          <input
            autocomplete="off"
            autocapitalize="none"
            spellcheck="false"
            [formField]="form.username"
          />
        </app-field>
        <app-field
          label="Token"
          hint="Un token classic con permiso read:packages: ghcr.io no admite los fine-grained. No se vuelve a mostrar."
        >
          <input type="password" autocomplete="off" placeholder="ghp_…" [formField]="form.token" />
        </app-field>
        @if (sending.error(); as error) {
          <div class="notice bad" role="alert">{{ error }}</div>
        }
        <button type="submit" class="primary" [disabled]="form().submitting()">
          {{ r.username ? 'Sustituir' : 'Iniciar sesión' }}
        </button>
      </form>
    }
    @if (closing()) {
      <app-confirm-dialog
        heading="¿Cerrar la sesión en ghcr.io?"
        label="Cerrar sesión"
        [action]="logOut"
        (closed)="closing.set(false)"
        >Muelle no podrá descargar imágenes privadas. Los contenedores en marcha siguen
        igual.</app-confirm-dialog
      >
    }
  `,
})
export class RegistryPage {
  private readonly api = inject(Api);
  private readonly toaster = inject(Toaster);

  protected readonly registry = httpResource<{ username: string }>(() => '/api/settings/registry');
  protected readonly shown = lastValue(this.registry);
  protected readonly closing = signal(false);

  private readonly model = linkedSignal(() => ({
    username: this.shown()?.username ?? '',
    token: '',
  }));
  protected readonly sending = submission(async () => {
    await this.api.put('/api/settings/registry', this.model());
    this.toaster.show('Sesión iniciada en ghcr.io');
    this.form().reset();
    this.registry.reload();
  });
  protected readonly form = form(
    this.model,
    (login) => {
      filled(login.username);
      filled(login.token);
    },
    this.sending,
  );

  protected readonly logOut = async () => {
    await this.api.delete('/api/settings/registry');
    this.toaster.show('Sesión cerrada');
    this.registry.reload();
  };
}
