import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Api } from './api';
import { apiInterceptor } from './api-interceptor';
import { Session } from './session';

describe('apiInterceptor', () => {
  let api: Api;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([apiInterceptor])),
        provideHttpClientTesting(),
      ],
    });
    api = TestBed.inject(Api);
    http = TestBed.inject(HttpTestingController);
  });

  it('muestra el mensaje del servidor', async () => {
    const result = expect(api.get('/api/state')).rejects.toThrow('No permitido');
    http.expectOne('/api/state').flush({ error: 'No permitido' }, { status: 403, statusText: '' });
    await result;
  });

  it('explica una respuesta que no es de Muelle', async () => {
    const result = expect(api.get('/api/state')).rejects.toThrow('Respuesta no válida');
    http.expectOne('/api/state').flush('<html>', { status: 502, statusText: '' });
    await result;
  });

  it('un 401 cierra la sesión, salvo al entrar', async () => {
    const session = TestBed.inject(Session);
    const login = expect(api.post('/api/login')).rejects.toThrow('Contraseña incorrecta');
    http
      .expectOne('/api/login')
      .flush({ error: 'Contraseña incorrecta' }, { status: 401, statusText: '' });
    await login;
    expect(session.user()).toBeUndefined();

    const state = expect(api.get('/api/state')).rejects.toThrow('Inicia sesión');
    http.expectOne('/api/state').flush({ error: 'x' }, { status: 401, statusText: '' });
    await state;
    expect(session.user()).toBeNull();
  });

  it.each([
    '/api/stacks/../users',
    '/api//otra.web/x',
    '/api/stacks/a\\b',
    'https://otra.web/api/x',
  ])('no pide %s', async (path) => {
    await expect(api.get(path)).rejects.toThrow('No existe');
    http.expectNone(() => true);
  });
});
