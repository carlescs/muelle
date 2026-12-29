import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { apiInterceptor } from '../core/api-interceptor';
import { Session } from '../core/session';
import { Login } from './login';

describe('Login', () => {
  let fixture: ComponentFixture<Login>;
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
    fixture = TestBed.createComponent(Login);
    page = fixture.nativeElement;
    await fixture.whenStable();
  });

  function type(selector: string, value: string): void {
    const input = page.querySelector<HTMLInputElement>(selector)!;
    input.value = value;
    input.dispatchEvent(new Event('input'));
  }

  async function submit(): Promise<void> {
    page.querySelector('form')!.dispatchEvent(new Event('submit'));
    await fixture.whenStable();
  }

  it('señala los campos vacíos sin preguntar al servidor', async () => {
    await submit();
    expect(page.querySelectorAll('.field-error')).toHaveLength(2);
    expect(page.querySelector('input')!.getAttribute('aria-invalid')).toBe('true');
    http.expectNone('/api/login');
  });

  it('se puede reintentar sin cambiar nada después de un error', async () => {
    const password = crypto.randomUUID();
    type('[autocomplete=username]', 'admin');
    type('[type=password]', password);
    await submit();
    http.expectOne('/api/login').flush({ error: 'Espera' }, { status: 429, statusText: '' });
    await vi.waitFor(() =>
      expect(page.querySelector('[role=alert]')?.textContent).toContain('Espera'),
    );

    await submit();
    const request = http.expectOne('/api/login');
    expect(request.request.body).toEqual({ username: 'admin', password });
    request.flush({ ok: true });
    const me = { id: 1, username: 'admin', role: 'admin', disabled: false };
    await vi.waitFor(() => http.expectOne('/api/me').flush(me));
    await vi.waitFor(() => expect(TestBed.inject(Session).can('admin')).toBe(true));
  });
});
