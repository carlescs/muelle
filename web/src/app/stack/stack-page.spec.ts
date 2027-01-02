import { signal } from '@angular/core';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { Live } from '../core/live';
import { Deployment, StackDetail } from '../core/models';
import { Session } from '../core/session';
import { StackPage } from './stack-page';

const deployment = (id: number, status: Deployment['status']): Deployment => ({
  id,
  stack: 'web',
  status,
  trigger: 'manual',
  created: '2026-01-01T00:00:00Z',
  started: '2026-01-01T00:00:00Z',
});

function detail(...deployments: Deployment[]): StackDetail {
  const [last] = deployments;
  return {
    stack: {
      name: 'web',
      file: 'web/compose.yaml',
      env: 'A=1',
      tagVar: 'TAG',
      autoDeploy: true,
      autoRollback: false,
      rolling: [],
      hookSecret: 's',
    },
    summary: {
      name: 'web',
      file: 'web/compose.yaml',
      autoDeploy: true,
      pending: false,
      updates: [],
      updatesChecked: null,
      unchecked: [],
      canPropose: true,
      drift: [],
      last,
      current: null,
    },
    deployments,
    updates: null,
    containers: [],
  };
}

describe('StackPage', () => {
  let fixture: ComponentFixture<StackPage>;
  let page: HTMLElement;
  let http: HttpTestingController;
  // follow recibe primero el detalle del stack y después el registro abierto.
  const followed: { reload(): boolean }[] = [];

  beforeEach(() => {
    followed.length = 0;
    TestBed.configureTestingModule({
      providers: [
        provideHttpClientTesting(),
        { provide: Session, useValue: { can: () => true, user: signal(null) } },
        { provide: Live, useValue: { follow: (r: never) => followed.push(r), refresh: () => {} } },
      ],
    });
    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(StackPage);
    fixture.componentRef.setInput('name', 'web');
    fixture.autoDetectChanges();
    page = fixture.nativeElement;
    TestBed.tick();
  });

  async function answer(body: StackDetail): Promise<void> {
    http.expectOne('/api/stacks/web').flush(body);
    await vi.waitFor(() => expect(page.querySelector('h1')).toBeTruthy());
    await settle();
  }

  async function settle(): Promise<void> {
    await new Promise((r) => setTimeout(r));
    TestBed.tick();
  }

  async function reload(body: StackDetail): Promise<void> {
    followed[0].reload();
    TestBed.tick();
    await answer(body);
  }

  const log = (offset: number) => http.expectOne((r) => r.params.get('offset') === `${offset}`);

  it('abre solo el registro del despliegue en marcha y añade lo nuevo', async () => {
    await answer(detail(deployment(5, 'running')));
    log(0).flush({ status: 'running', text: 'uno\n', offset: 4 });
    await settle();
    const pre = page.querySelector('pre.log')!;
    expect(pre.textContent!.trim()).toBe('uno');
    const first = [...pre.childNodes].find((n) => n.textContent === 'uno\n');
    expect(first).toBeTruthy();

    followed[1].reload();
    TestBed.tick();
    log(4).flush({ status: 'success', text: 'dos', offset: 7 });
    await settle();
    log(7).flush({ status: 'success', text: '', offset: 7 }); // hasta el final
    await settle();
    expect(pre.textContent).toContain('uno\ndos');
    expect([...pre.childNodes]).toContain(first); // no se ha vuelto a crear
  });

  it('no vuelve a abrir el registro que ha cerrado el usuario', async () => {
    await answer(detail(deployment(5, 'queued')));
    log(0).flush({ status: 'queued', text: '', offset: 0 });
    await settle();
    page.querySelector<HTMLButtonElement>('button[aria-expanded=true]')!.click();
    TestBed.tick();
    expect(page.querySelector('pre.log')).toBeNull();

    await reload(detail(deployment(5, 'running')));
    expect(page.querySelector('pre.log')).toBeNull();
    await reload(detail(deployment(6, 'running'), deployment(5, 'success')));
    expect(page.querySelector('pre.log')).not.toBeNull();
  });

  it('guarda si debe volver atrás y dice cuándo ha sido automático', async () => {
    const back = { ...deployment(3, 'success'), trigger: 'auto-rollback' as const, rollbackOf: 1 };
    await answer(detail(back, deployment(2, 'failed')));
    expect(page.textContent).toContain('Vuelta atrás automática a #1');

    page.querySelectorAll<HTMLInputElement>('.check input')[1].click();
    page.querySelector('form')!.dispatchEvent(new Event('submit'));
    await settle();
    const { request } = http.expectOne((r) => r.method === 'PUT');
    expect(request.body).toEqual({
      env: 'A=1',
      tagVar: 'TAG',
      autoDeploy: true,
      autoRollback: true,
      rolling: [],
    });
  });

  it('elige qué servicios se actualizan sin corte, salvo los que lo deciden en su compose', async () => {
    const container = (service: string, rolling: '' | 'true' | 'false' = '') => ({
      name: `web-${service}-1`,
      service,
      rolling,
      image: 'x',
      state: 'running',
      health: '',
      exitCode: 0,
    });
    const body = detail(deployment(1, 'success'));
    body.containers = [container('web'), container('api', 'true'), container('db', 'false')];
    body.stack.rolling = ['viejo', 'db'];
    await answer(body);
    const boxes = [...page.querySelectorAll<HTMLInputElement>('fieldset input')];
    const names = boxes.map((x) => x.closest('label')!.textContent!.trim().split(/\s/)[0]);
    expect(names).toEqual(['api', 'db', 'viejo', 'web']);
    expect(boxes.map((x) => x.checked)).toEqual([true, false, true, false]);
    expect(boxes.map((x) => x.disabled)).toEqual([true, true, false, false]);

    boxes[2].click();
    boxes[3].click();
    page.querySelector('form')!.dispatchEvent(new Event('submit'));
    await settle();
    const { request } = http.expectOne((r) => r.method === 'PUT');
    expect(request.body.rolling).toEqual(['db', 'web']);
  });

  it('crea un solo PR para los servicios con la misma imagen', async () => {
    const services = ['web', 'worker'].map((service) => ({
      service,
      image: 'app:1',
      rebuilt: false,
      pinned: false,
      newerTag: '2',
    }));
    await answer({
      ...detail(deployment(1, 'success')),
      updates: { checked: '2026-01-01T00:00:00Z', services },
    });
    page.querySelector<HTMLButtonElement>('[aria-label="Crear PR para worker"]')!.click();
    const url = 'https://github.com/yo/stacks/pull/7';
    const sent = http.expectOne('/api/stacks/web/pull-request');
    expect(sent.request.body).toEqual({ service: 'worker' });
    sent.flush({ number: 7, url, existing: false });
    await settle();
    expect(page.querySelector('[aria-label^="Crear PR"]')).toBeNull();
    expect(page.querySelectorAll(`a[href="${url}"]`)).toHaveLength(2);
  });

  it('actualiza un solo servicio y no lo ofrece mientras está en marcha', async () => {
    const services = ['db', 'web'].map((service) => ({
      service,
      image: `${service}:1`,
      rebuilt: true,
      pinned: false,
    }));
    const updates = { checked: '2026-01-01T00:00:00Z', services };
    const button = (service: string) =>
      page.querySelector<HTMLButtonElement>(`button[aria-label="Actualizar ${service}"]`)!;
    await answer({ ...detail(deployment(1, 'success')), updates });
    button('web').click();
    const request = http.expectOne('/api/stacks/web/deploy');
    expect(request.request.body).toEqual({ services: ['web'] });
    request.flush({ id: 2 });
    await settle();

    const running = { ...deployment(2, 'queued'), services: ['web'] };
    await reload({ ...detail(running, deployment(1, 'success')), updates });
    expect(button('web').disabled).toBe(true);
    expect(button('db').disabled).toBe(false);
  });

  it('dice qué se ha cambiado fuera de Muelle', async () => {
    const body = detail(deployment(1, 'success'));
    body.summary.drift = [{ service: 'db', what: 'usa otra imagen' }];
    await answer(body);
    expect(page.querySelector('.notice')!.textContent).toMatch(/db\s+usa otra imagen/);
  });

  it('una recarga no pisa lo que se está escribiendo', async () => {
    await answer(detail());
    const env = page.querySelector('textarea')!;
    expect(env.value).toBe('A=1');
    env.value = 'A=2';
    env.dispatchEvent(new Event('input'));
    await reload(detail());
    expect(env.value).toBe('A=2');
  });
});
