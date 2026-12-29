import { inject } from '@angular/core';
import { Router } from '@angular/router';
import { Session } from '../core/session';

/**
 * Lleva al inicio a quien no puede configurar Muelle. No es un guard porque la dirección se resuelve
 * también sin sesión: la página se crea después de entrar.
 */
export function adminOnly(): void {
  if (!inject(Session).can('admin')) void inject(Router).navigateByUrl('/');
}
