import { httpResource } from '@angular/common/http';
import {
  Component,
  ElementRef,
  computed,
  inject,
  input,
  linkedSignal,
  viewChild,
} from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { Live, lastValue } from '../core/live';
import { State, User } from '../core/models';
import { Session } from '../core/session';
import { ROLE_NAMES } from '../shared/roles';
import { Icon } from './icon';

const SETTINGS = ['repos', 'users', 'notifications', 'telemetry', 'registry', 'muelle'];

/**
 * Un solo menú: barra inferior de pestañas en el móvil, barra lateral desde 768 px. En las dos, los
 * ajustes sustituyen al menú principal y la cuenta no se mueve.
 */
@Component({
  selector: 'app-menu',
  imports: [Icon, RouterLink],
  templateUrl: './menu.html',
})
export class Menu {
  readonly user = input.required<User>();

  private readonly router = inject(Router);
  protected readonly session = inject(Session);
  protected readonly roleNames = ROLE_NAMES;
  protected readonly isAdmin = computed(() => this.session.can('admin'));

  /** Cuántas imágenes nuevas hay. */
  private readonly state = httpResource<State>(() => '/api/state');
  private readonly shown = lastValue(this.state);
  protected readonly updates = computed(
    () => this.shown()?.stacks.reduce((n, s) => n + s.updates.length, 0) ?? 0,
  );

  constructor() {
    inject(Live).follow(this.state, () => ['state']);
  }

  protected readonly page = computed(() => {
    const url = this.router.lastSuccessfulNavigation()?.finalUrl;
    const page = url?.root.children['primary']?.segments[0]?.path ?? '';
    return page === 'stack' ? '' : page;
  });
  protected readonly inSettings = computed(() => SETTINGS.includes(this.page()));

  /** Al cambiar de página se elige el menú que la contiene; después manda lo que abra el usuario. */
  protected readonly settingsOpen = linkedSignal({
    source: this.page,
    computation: () => this.isAdmin() && this.inSettings(),
  });

  private readonly openButton = viewChild<ElementRef<HTMLButtonElement>>('openButton');
  private readonly backButton = viewChild<ElementRef<HTMLButtonElement>>('backButton');

  /** El botón pulsado desaparece: el foco pasa al equivalente. */
  protected showSettings(open: boolean): void {
    this.settingsOpen.set(open);
    const next = open ? this.backButton() : this.openButton();
    // El panel entra deslizándose: sin preventScroll, el navegador lo movería de golpe.
    setTimeout(() => next?.nativeElement.focus({ preventScroll: true }));
  }

  protected current(page: string): 'page' | null {
    return this.page() === page ? 'page' : null;
  }
}
