import { Service, inject } from '@angular/core';
import { Api } from './api';

const MESSAGES: Record<string, string> = {
  InvalidStateError: 'Este dispositivo ya tiene una llave de acceso para tu usuario',
  NotAllowedError:
    'No se ha usado ninguna llave de acceso: se ha cancelado o se ha agotado el tiempo',
  AbortError: 'No se ha usado ninguna llave de acceso: se ha cancelado o se ha agotado el tiempo',
  SecurityError:
    'Las llaves de acceso necesitan que abras Muelle con un nombre de dominio, no con una dirección IP',
};

/** Espera al diálogo del navegador y traduce sus errores, que vienen en inglés. */
async function ask(dialog: () => Promise<Credential | null>): Promise<unknown> {
  try {
    return ((await dialog()) as PublicKeyCredential).toJSON();
  } catch (e) {
    const known = e instanceof Error && MESSAGES[e.name];
    if (!known) console.error(e);
    throw new Error(known || 'El navegador no ha podido usar la llave de acceso', { cause: e });
  }
}

/** Llaves de acceso (passkeys). */
@Service()
export class Passkeys {
  private readonly api = inject(Api);

  /** Solo existen con HTTPS y en navegadores que convierten sus datos a JSON. */
  readonly supported =
    window.isSecureContext &&
    'PublicKeyCredential' in window &&
    'parseRequestOptionsFromJSON' in PublicKeyCredential &&
    'toJSON' in PublicKeyCredential.prototype;

  /** Inicia sesión con una llave. */
  async logIn(): Promise<void> {
    const options = await this.api.post<PublicKeyCredentialRequestOptionsJSON>(
      '/api/login/passkey/options',
    );
    const credential = await ask(() =>
      navigator.credentials.get({
        publicKey: PublicKeyCredential.parseRequestOptionsFromJSON(options),
      }),
    );
    await this.api.post('/api/login/passkey', { credential });
  }

  /** Crea una llave para el usuario actual. */
  async add(name: string, password: string): Promise<void> {
    const options = await this.api.post<PublicKeyCredentialCreationOptionsJSON>(
      '/api/me/passkeys/options',
      { current: password },
    );
    const credential = await ask(() =>
      navigator.credentials.create({
        publicKey: PublicKeyCredential.parseCreationOptionsFromJSON(options),
      }),
    );
    await this.api.post('/api/me/passkeys', { name, credential });
  }
}
