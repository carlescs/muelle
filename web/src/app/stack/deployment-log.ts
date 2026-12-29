import { Component, inject, input, resource } from '@angular/core';
import { Api } from '../core/api';
import { Live, lastValue } from '../core/live';
import { DeploymentStatus } from '../core/models';
import { LogView } from '../shared/log-view';

interface Chunk {
  status: DeploymentStatus;
  text: string;
  offset: number;
}

/** El registro de un despliegue, que crece mientras está en marcha. */
@Component({
  selector: 'app-deployment-log',
  imports: [LogView],
  template: `<pre appLog [chunks]="chunks() ?? []"></pre>`,
})
export class DeploymentLog {
  readonly id = input.required<number>();

  private readonly api = inject(Api);
  private read = { id: 0, chunks: [] as readonly string[], offset: 0, done: false };

  private readonly log = resource({
    params: () => this.id(),
    loader: ({ params, abortSignal }) => this.readNew(params, abortSignal),
  });
  protected readonly chunks = lastValue(this.log, this.id);

  constructor() {
    inject(Live).follow(
      this.log,
      () => [`log:${this.id()}`],
      () => !this.read.done,
    );
  }

  /** Añade lo que falta. Ya terminado llega en trozos y no habrá más avisos: se lee hasta el final. */
  private async readNew(id: number, abort: AbortSignal): Promise<readonly string[]> {
    if (this.read.id !== id) this.read = { id, chunks: [], offset: 0, done: false };
    const { read } = this;
    while (!read.done) {
      const { status, text, offset } = await this.api.get<Chunk>(`/api/deployments/${id}/log`, {
        offset: read.offset,
      });
      if (abort.aborted) break;
      if (text) read.chunks = [...read.chunks, text];
      read.offset = offset;
      if (status === 'queued' || status === 'running') break;
      read.done = text === '';
    }
    return read.chunks;
  }
}
