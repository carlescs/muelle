import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { signal } from '@angular/core';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { apiInterceptor } from '../core/api-interceptor';
import { Live } from '../core/live';
import { Deployment, ServiceUpdate, StackSummary, State } from '../core/models';
import { Session } from '../core/session';
import { UpdatesPage } from './updates-page';

const rebuilt = (service: string): ServiceUpdate => ({
  service,
  image: `${service}:latest`,
  rebuilt: true,
  pinned: false,
});

const stack = (name: string, ...updates: ServiceUpdate[]): StackSummary => ({
  name,
  file: `${name}/compose.yaml`,
  autoDeploy: false,
  pending: false,
  updates,
  updatesChecked: '2026-01-01T00:00:00Z',
  unchecked: [],
  canPropose: true,
  drift: [],
  last: null,
  current: null,
});

const deployment = (
  id: number,
  name: string,
  status: Deployment['status'],
  ...services: string[]
): Deployment => ({
  id,
  stack: name,
  status,
  services,
  trigger: 'manual',
  created: '2026-01-01T00:00:00Z',
});

const state = (...stacks: StackSummary[]): State => ({ repos: [], stacks, warning: '' });

describe('UpdatesPage', () => {
  let fixture: ComponentFixture<UpdatesPage>;
  let page: HTMLElement;
  let http: HttpTestingController;
  let role: 'viewer' | 'operator';
  // follow recibe primero el estado, después los despliegues lanzados y luego el registro abierto.
  const followed: { reload(): boolean }[] = [];

  beforeEach(() => {
    role = 'operator';
    followed.length = 0;
    vi.stubGlobal('scrollTo', () => {});
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([apiInterceptor])),
        provideHttpClientTesting(),
        provideRouter([]),
        {
          provide: Session,
          useValue: { can: (r: string) => r === 'viewer' || role !== 'viewer', user: signal(null) },
        },
        { provide: Live, useValue: { follow: (r: never) => followed.push(r), refresh: () => {} } },
      ],
    });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => vi.unstubAllGlobals());

  async function open(body: State): Promise<void> {
    fixture = TestBed.createComponent(UpdatesPage);
    fixture.autoDetectChanges();
    page = fixture.nativeElement;
    TestBed.tick();
    http.expectOne('/api/state').flush(body);
    await settle();
  }

  async function settle(): Promise<void> {
    await new Promise((r) => setTimeout(r));
    TestBed.tick();
  }

  const button = (text: string) =>
    [...page.querySelectorAll('button')].find((b) => b.textContent!.trim().startsWith(text))!;
  const box = (text: string) =>
    [...page.querySelectorAll('label')]
      .find((l) => l.textContent!.trim().startsWith(text))!
      .querySelector('input')!;
  const tabs = () => [...page.querySelectorAll<HTMLElement>('[role=tab]')];
  const tabTexts = () => tabs().map((t) => t.textContent!.trim().split(/\s+/).join(' '));
  const shownTab = () => page.querySelector('[aria-selected=true]')!.textContent!.trim();

  const deploy = (name: string) => http.expectOne(`/api/stacks/${name}/deploy`);
  const launched = (ids: string) =>
    http.expectOne((r) => r.url === '/api/deployments' && r.params.get('ids') === ids);
  const log = (id: number) =>
    http
      .expectOne((r) => r.url === `/api/deployments/${id}/log`)
      .flush({ status: 'running', text: `registro ${id}`, offset: 1 });

  async function launch(): Promise<void> {
    button('Actualizar').click();
    await settle();
  }

  it('lanza un despliegue por stack solo con lo marcado y enseña cada registro en su pestaña', async () => {
    await open(state(stack('a', rebuilt('db'), rebuilt('web')), stack('b', rebuilt('app'))));
    expect(page.querySelector('.selection')).toBeNull();
    box('web').click();
    box('b').click();
    await settle();
    expect(box('a').indeterminate).toBe(true);
    expect(box('b').checked).toBe(true);
    expect(page.querySelector('.selection')!.textContent).toMatch(/2\s+imágenes/);

    await launch();
    const first = deploy('a');
    expect(first.request.body).toEqual({ services: ['web'] });
    first.flush({ id: 7 });
    await settle();
    const second = deploy('b');
    expect(second.request.body).toEqual({ services: ['app'] });
    second.flush({ id: 8 });
    await settle();
    expect(page.querySelector('.selection')).toBeNull();

    launched('7,8').flush([
      deployment(7, 'a', 'running', 'web'),
      deployment(8, 'b', 'queued', 'app'),
    ]);
    await settle();
    expect(tabTexts()).toEqual(['a Desplegando', 'b En cola']);
    expect(shownTab()).toMatch(/^a/);
    log(7);
    await settle();
    expect(page.querySelector('pre.log')!.textContent).toContain('registro 7');
    expect(box('web').disabled).toBe(true); // ya se está actualizando
    expect(box('db').disabled).toBe(false);

    // Al terminar uno se pasa solo al siguiente.
    followed[1].reload();
    TestBed.tick();
    launched('7,8').flush([
      deployment(7, 'a', 'success', 'web'),
      deployment(8, 'b', 'running', 'app'),
    ]);
    await settle();
    expect(shownTab()).toMatch(/^b/);
    log(8);

    // Pero no si el usuario ha elegido otra pestaña.
    tabs()[1].dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowLeft', bubbles: true }));
    await settle();
    expect(shownTab()).toMatch(/^a/);
    log(7);
    followed[1].reload();
    TestBed.tick();
    launched('7,8').flush([
      deployment(7, 'a', 'success', 'web'),
      { ...deployment(8, 'b', 'failed', 'app'), error: 'no arranca' },
    ]);
    await settle();
    expect(shownTab()).toMatch(/^a/);
    expect(page.textContent).toContain('1 de 2 con errores');

    button('Ocultar').click();
    await settle();
    expect(tabs()).toHaveLength(0);
  });

  it('si un stack no se puede actualizar, dice por qué y deja lo suyo marcado', async () => {
    await open(state(stack('a', rebuilt('web')), stack('b', rebuilt('app'))));
    box('Seleccionar todo').click();
    await settle();
    await launch();
    deploy('a').flush({ error: 'no está sano' }, { status: 400, statusText: 'Bad Request' });
    await settle();
    deploy('b').flush({ id: 3 });
    await settle();
    launched('3').flush([deployment(3, 'b', 'queued', 'app')]);
    await settle();
    expect(page.querySelector('.notice.bad')!.textContent).toContain('a: no está sano');
    expect(box('web').checked).toBe(true);
    expect(tabTexts()).toEqual(['b En cola']);
  });

  it('añade pestañas mientras quede algo en marcha y no enseña los sustituidos', async () => {
    await open(state(stack('a', rebuilt('db'), rebuilt('web'))));
    box('db').click();
    await settle();
    await launch();
    deploy('a').flush({ id: 1 });
    await settle();
    launched('1').flush([deployment(1, 'a', 'queued', 'db')]);
    await settle();
    box('web').click();
    await settle();
    await launch();
    deploy('a').flush({ id: 2 });
    await settle();
    launched('1,2').flush([
      deployment(1, 'a', 'superseded', 'db'),
      deployment(2, 'a', 'running', 'db', 'web'),
    ]);
    await settle();
    expect(tabTexts()).toEqual(['a Desplegando']);
    expect(page.querySelector('[role=tabpanel]')!.textContent).toContain('#2 · db, web');
  });

  it('busca en todos los stacks de uno en uno, aunque alguno falle', async () => {
    await open(state(stack('a'), stack('b')));
    expect(page.textContent).toContain('Todo está al día');
    button('Buscar').click();
    await settle();
    expect(button('Buscando…').textContent).toContain('1 de 2');
    http.expectNone('/api/stacks/b/updates');
    http
      .expectOne('/api/stacks/a/updates')
      .flush({ error: 'sin red' }, { status: 503, statusText: 'Unavailable' });
    await settle();
    http.expectOne('/api/stacks/b/updates').flush({ checked: '', services: [] });
    await settle();
    http.expectOne('/api/state').flush(state(stack('a'), stack('b', rebuilt('app'))));
    await settle();
    expect(page.querySelector('.notice.bad')!.textContent).toContain('a: sin red');
    expect(box('app').disabled).toBe(false);
    expect(button('Buscar').disabled).toBe(false);
  });

  it('filtra lo que se instala directamente y lo que necesita un PR', async () => {
    const newer = { ...rebuilt('db'), rebuilt: false, newerTag: '2' };
    const pinned = { ...rebuilt('cache'), pinned: true };
    const both = { ...rebuilt('app'), newerTag: '3' };
    await open(state(stack('a', rebuilt('web'), newer), stack('b', pinned), stack('c', both)));
    const rows = () =>
      [...page.querySelectorAll('.row.update strong')].map((e) => e.textContent!.trim());
    const filters = () =>
      [...page.querySelectorAll('.filters button')].map((b) =>
        b.textContent!.trim().split(/\s+/).join(' '),
      );
    expect(filters()).toEqual(['Todas 4', 'Directas 2', 'Necesitan PR 3']);
    expect(rows()).toEqual(['web', 'db', 'cache', 'app']);
    box('web').click();
    await settle();

    button('Necesitan PR').click();
    await settle();
    expect(button('Necesitan PR').getAttribute('aria-pressed')).toBe('true');
    expect(rows()).toEqual(['db', 'cache', 'app']);
    expect(page.querySelector('.selection')).toBeNull(); // no se actualiza lo que no se ve

    button('Directas').click();
    await settle();
    expect(rows()).toEqual(['web', 'app']);
    expect(box('web').checked).toBe(true);
  });

  it('dice que nada pasa el filtro', async () => {
    await open(state(stack('a', rebuilt('web'))));
    button('Necesitan PR').click();
    await settle();
    expect(page.textContent).toContain('Ninguna con este filtro');
    button('Todas').click();
    await settle();
    expect(box('web')).toBeTruthy();
  });

  it('no deja marcar lo que se cambia en Git ni enseña casillas a quien solo mira', async () => {
    const newer = { ...rebuilt('db'), rebuilt: false, newerTag: '2' };
    const body = state(stack('a', newer), { ...stack('b'), unchecked: ['app'] });
    await open(body);
    expect(box('db').disabled).toBe(true);
    expect(box('Seleccionar todo').disabled).toBe(true);
    expect(button('Crear PR')).toBeTruthy();
    expect(page.textContent).toContain('No se ha podido comprobar del todo: b/app');

    fixture.destroy();
    role = 'viewer';
    await open(body);
    expect(page.querySelector('input')).toBeNull();
    expect(button('Buscar')).toBeUndefined();
    expect(button('Novedades')).toBeTruthy();
  });
});
