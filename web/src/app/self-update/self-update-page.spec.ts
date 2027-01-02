import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { apiInterceptor } from '../core/api-interceptor';
import { SelfUpdate } from '../core/models';
import { SelfUpdatePage } from './self-update-page';

const URL = '/api/settings/update';
const FOUND = { service: 'muelle', image: 'ghcr.io/x/muelle:latest', rebuilt: true, pinned: false };
const run = (phase: 'waiting' | 'done', busy: boolean): SelfUpdate['run'] => ({
  phase,
  busy,
  user: 'admin',
  error: '',
  started: '2027-01-02T10:00:00Z',
  finished: busy ? null : '2027-01-02T10:01:00Z',
});

describe('SelfUpdatePage', () => {
  let fixture: ComponentFixture<SelfUpdatePage>;
  let page: HTMLElement;
  let http: HttpTestingController;

  // El navegador de las pruebas no tiene <dialog>.
  beforeEach(() => {
    HTMLDialogElement.prototype.showModal = vi.fn();
  });

  async function open(state: Partial<SelfUpdate>): Promise<void> {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([apiInterceptor])),
        provideHttpClientTesting(),
      ],
    });
    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(SelfUpdatePage);
    page = fixture.nativeElement;
    await answer(state);
  }

  async function answer(state: Partial<SelfUpdate>): Promise<void> {
    const body = { found: FOUND, problem: '', run: null, log: '', ...state };
    await vi.waitFor(() => http.expectOne(URL).flush(body));
    await fixture.whenStable();
  }

  const button = (text: string) =>
    [...page.querySelectorAll('button')].find((b) => b.textContent.trim() === text);

  it('pide confirmación antes de actualizar', async () => {
    await open({});
    button('Actualizar')!.click();
    await fixture.whenStable();
    page.querySelector<HTMLButtonElement>('app-confirm-dialog button.primary')!.click();
    await fixture.whenStable();
    expect(http.match(URL).map((r) => r.request.method)).toEqual(['POST']);
  });

  it('enseña el avance y, al terminar, ofrece recargar', async () => {
    await open({ run: run('waiting', true) });
    expect(page.textContent).toContain('Esperando a que termine');
    expect(button('Actualizar')).toBeUndefined();
    fixture.componentInstance['page'].reload();
    await answer({ run: run('done', false), found: { ...FOUND, rebuilt: false } });
    expect(page.textContent).toContain('Está al día');
    expect(button('Recargar la web')).toBeDefined();
  });

  it('dice por qué no puede', async () => {
    await open({ found: null, problem: 'no hay con qué compararla' });
    expect(page.textContent).toContain('no hay con qué compararla');
    expect(button('Actualizar')).toBeUndefined();
  });
});
