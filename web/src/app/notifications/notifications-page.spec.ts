import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { apiInterceptor } from '../core/api-interceptor';
import { NotificationsPage } from './notifications-page';

const URL = '/api/settings/notifications';
const SAVED = {
  enabled: false,
  ntfy: true,
  url: '',
  hasHeaders: true,
  deployments: true,
  containers: true,
  updates: false,
  problem: '',
};

describe('NotificationsPage', () => {
  let fixture: ComponentFixture<NotificationsPage>;
  let page: HTMLElement;
  let http: HttpTestingController;

  beforeEach(async () => {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([apiInterceptor])),
        provideHttpClientTesting(),
      ],
    });
    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(NotificationsPage);
    page = fixture.nativeElement;
    await vi.waitFor(() => http.expectOne(URL).flush(SAVED));
    await fixture.whenStable();
    page.querySelector<HTMLInputElement>('[type=checkbox]')!.click(); // Enviar avisos
  });

  async function submit(): Promise<void> {
    page.querySelector('form')!.dispatchEvent(new Event('submit'));
    await fixture.whenStable();
  }

  it('pide la dirección si se activan', async () => {
    await submit();
    expect(page.querySelector('.field-error')?.textContent).toContain('Rellena');
    http.expectNone(URL);
  });

  it('conserva las cabeceras guardadas y enseña por qué falla el envío', async () => {
    const input = page.querySelector<HTMLInputElement>('[type=url]')!;
    input.value = 'https://ntfy.sh/tema';
    input.dispatchEvent(new Event('input'));
    await submit();
    const request = http.expectOne(URL);
    expect(request.request.method).toBe('PUT');
    expect(request.request.body).toEqual({
      enabled: true,
      ntfy: true,
      url: 'https://ntfy.sh/tema',
      headers: null,
      deployments: true,
      containers: true,
      updates: false,
    });
    const saved = { ...SAVED, enabled: true, url: 'https://ntfy.sh/tema', problem: 'responde 403' };
    request.flush(saved);
    await vi.waitFor(() => http.expectOne(URL).flush(saved));
    await vi.waitFor(() => expect(page.textContent).toContain('responde 403'));
  });
});
