import { SchemaPath, minLength, required, validate } from '@angular/forms/signals';

const PASSWORD_LENGTH = 12;

export const filled = (path: SchemaPath<string>) =>
  required(path, { message: 'Rellena este campo.' });

/** Una contraseña nueva. */
export function newPassword(path: SchemaPath<string>): void {
  filled(path);
  minLength(path, PASSWORD_LENGTH, {
    message: `Usa al menos ${PASSWORD_LENGTH} caracteres.`,
  });
}

/** Una dirección http o https, o nada. */
export const httpUrl = (path: SchemaPath<string>) =>
  validate(path, ({ value }) => {
    const text = value().trim();
    if (!text || (/^https?:\/\//i.test(text) && URL.canParse(text))) return undefined;
    return { kind: 'url', message: 'Escribe una dirección que empiece por https:// o http://.' };
  });
