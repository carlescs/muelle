import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Live, lastValue } from './live';
import { Session } from './session';

class FakeEventSource {
  static readonly CLOSED = 2;
  static last: FakeEventSource;
  readyState = 1;
  onopen = () => {};
  onmessage = (_: { data: string }) => {};
  onerror = () => {};
  close = vi.fn();

  constructor() {
    FakeEventSource.last = this;
  }

  send(...topics: string[]): void {
    this.onmessage({ data: JSON.stringify(topics) });
  }
}

/** Un Resource cuya carga termina cuando lo dice la prueba. */
class FakeResource {
  readonly value = signal<string | undefined>('uno');
  readonly isLoading = signal(false);
  readonly error = signal<Error | undefined>(undefined);
  readonly reload = vi.fn(() => {
    this.isLoading.set(true);
    return true;
  });
  hasValue = () => !this.error() && this.value() !== undefined;
}

describe('Live', () => {
  let resource: FakeResource;
  const signedIn = signal(true);
  const busy = signal(false);
  const session = { signedIn, load: vi.fn(async () => {}) };

  beforeEach(() => {
    vi.useFakeTimers();
    vi.stubGlobal('EventSource', FakeEventSource);
    signedIn.set(true);
    busy.set(false);
    session.load.mockClear();
    resource = new FakeResource();
    TestBed.configureTestingModule({ providers: [{ provide: Session, useValue: session }] });
    TestBed.runInInjectionContext(() =>
      TestBed.inject(Live).follow(resource as never, () => ['state'], busy),
    );
    TestBed.tick();
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  it('recarga solo con los avisos que le interesan', () => {
    FakeEventSource.last.send('containers:web');
    TestBed.tick();
    expect(resource.reload).not.toHaveBeenCalled();
    FakeEventSource.last.send('state');
    TestBed.tick();
    expect(resource.reload).toHaveBeenCalledTimes(1);
  });

  it('atiende una sola vez, al terminar, los avisos que llegan durante una carga', () => {
    FakeEventSource.last.send('state');
    TestBed.tick();
    FakeEventSource.last.send('state');
    FakeEventSource.last.send('state');
    TestBed.tick();
    expect(resource.reload).toHaveBeenCalledTimes(1);
    resource.isLoading.set(false);
    TestBed.tick();
    expect(resource.reload).toHaveBeenCalledTimes(2);
    resource.isLoading.set(false);
    TestBed.tick();
    expect(resource.reload).toHaveBeenCalledTimes(2);
  });

  it.each([
    ['sin conexión', () => {}, 15_000],
    ['sin conexión y con algo en marcha', () => busy.set(true), 2000],
    ['después de un error', () => resource.error.set(new Error('x')), 5000],
  ])('sondea %s', (_, prepare, wait) => {
    prepare();
    TestBed.tick();
    vi.advanceTimersByTime(wait - 1);
    TestBed.tick();
    expect(resource.reload).not.toHaveBeenCalled();
    vi.advanceTimersByTime(1);
    TestBed.tick();
    expect(resource.reload).toHaveBeenCalledTimes(1);
  });

  it('vuelve a conectar si el servidor rechaza la conexión, tras comprobar la sesión', async () => {
    const first = FakeEventSource.last;
    first.readyState = FakeEventSource.CLOSED;
    first.onerror();
    await vi.advanceTimersByTimeAsync(5000);
    TestBed.tick();
    expect(session.load).toHaveBeenCalledTimes(1);
    expect(first.close).toHaveBeenCalled();
    expect(FakeEventSource.last).not.toBe(first);
  });

  it('se desconecta al salir', () => {
    signedIn.set(false);
    TestBed.tick();
    expect(FakeEventSource.last.close).toHaveBeenCalled();
  });
});

describe('lastValue', () => {
  it('conserva el valor si falla la recarga y lo olvida al cambiar la clave', () => {
    const resource = new FakeResource();
    const key = signal('a');

    @Component({ template: `{{ shown() }}` })
    class Host {
      shown = lastValue(resource as never, key);
    }
    const fixture = TestBed.createComponent(Host);
    const text = () => {
      TestBed.tick();
      return fixture.nativeElement.textContent.trim();
    };
    fixture.autoDetectChanges();
    expect(text()).toBe('uno');
    resource.error.set(new Error('x'));
    expect(text()).toBe('uno');
    key.set('b');
    expect(text()).toBe('');
  });
});
