import { httpResource } from '@angular/common/http';
import { Component, computed, inject, input, linkedSignal, signal } from '@angular/core';
import { Router } from '@angular/router';
import { Api } from '../core/api';
import { Live, lastValue } from '../core/live';
import { Deployment, StackDetail, UpdateCheck } from '../core/models';
import { Session } from '../core/session';
import { Action } from '../shared/action';
import { ConfirmDialog } from '../shared/confirm-dialog';
import { Deployer, isActive } from '../shared/deployments';
import { LogView } from '../shared/log-view';
import { StatusBadge, containerStatus } from '../shared/status';
import { DeploymentRow } from './deployment-row';
import { StackSettings } from './stack-settings';
import { UpdatesSection } from './updates-section';

@Component({
  selector: 'app-stack-page',
  imports: [
    Action,
    ConfirmDialog,
    DeploymentRow,
    LogView,
    StackSettings,
    StatusBadge,
    UpdatesSection,
  ],
  host: { class: 'block' },
  templateUrl: './stack-page.html',
})
export class StackPage {
  /** De la ruta. */
  readonly name = input.required<string>();

  private readonly api = inject(Api);
  private readonly deployer = inject(Deployer);
  private readonly live = inject(Live);
  private readonly router = inject(Router);
  protected readonly session = inject(Session);
  protected readonly containerStatus = containerStatus;

  private readonly path = computed(() => `/api/stacks/${this.name()}`);
  protected readonly detail = httpResource<StackDetail>(() => this.path());
  protected readonly shown = lastValue(this.detail, this.name);
  private readonly last = computed(() => this.shown()?.deployments[0]);

  /**
   * El despliegue con el registro abierto; 0 si no hay. El de uno nuevo se abre solo mientras está
   * en marcha o si ha fallado; después manda lo que abra o cierre el usuario.
   */
  protected readonly openLog = linkedSignal<Deployment | undefined, number>({
    source: this.last,
    computation: (last, previous) => {
      const interesting = isActive(last) || last?.status === 'failed';
      if (last && last.id !== previous?.source?.id && interesting && this.session.can('operator'))
        return last.id;
      return previous?.value ?? 0;
    },
  });

  /** Lo que ha respondido «Simular» o «Ver logs». */
  protected readonly output = linkedSignal<
    string,
    { kind: 'preview' | 'logs'; text: string } | null
  >({ source: this.name, computation: () => null });
  protected readonly removing = signal(false);

  constructor() {
    this.live.follow(
      this.detail,
      () => ['state', `containers:${this.name()}`],
      () => isActive(this.last()),
    );
  }

  protected toggleLog(id: number): void {
    this.openLog.update((open) => (open === id ? 0 : id));
  }

  protected updatesChecked(updates: UpdateCheck): void {
    this.detail.update((d) => d && { ...d, updates });
  }

  protected readonly deploy = () => this.deployer.deploy(this.name());

  protected readonly preview = async () => {
    this.output.set({ kind: 'preview', text: 'Simulando…' });
    try {
      const { output } = await this.api.post<{ output: string }>(`${this.path()}/preview`);
      this.output.set({ kind: 'preview', text: output });
    } catch (e) {
      this.output.set(null);
      throw e;
    }
  };

  protected readonly showLogs = async () => {
    const { output } = await this.api.get<{ output: string }>(`${this.path()}/logs`);
    this.output.set({ kind: 'logs', text: output });
  };

  protected readonly remove = async () => {
    await this.api.delete(this.path());
    await this.router.navigateByUrl('/');
  };
}
