import { HttpErrorResponse, HttpInterceptorFn } from '@angular/common/http';
import { inject } from '@angular/core';
import { catchError, throwError } from 'rxjs';
import { Session } from './session';

// Parte de la ruta puede salir de la dirección de la página. Sin puntos, barras invertidas ni
// barras dobles, un enlace preparado no puede llevar la petición a otro sitio.
const API_PATH = /^\/api(?:\/[\w-]+)+$/;

function explain(e: HttpErrorResponse): string {
  if (e.status === 0) return 'No se puede conectar con Muelle';
  const message: unknown = e.error?.error;
  return typeof message === 'string' ? message : 'Respuesta no válida del servidor';
}

/** Convierte los fallos en un Error con un mensaje para el usuario y detecta que la sesión ha caducado. */
export const apiInterceptor: HttpInterceptorFn = (req, next) => {
  if (!API_PATH.test(req.url)) return throwError(() => new Error('No existe'));
  const session = inject(Session);
  return next(req).pipe(
    catchError((e: HttpErrorResponse) => {
      if (e.status !== 401 || req.url.startsWith('/api/login'))
        return throwError(() => new Error(explain(e)));
      session.expire();
      return throwError(() => new Error('Inicia sesión'));
    }),
  );
};
