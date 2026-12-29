import { HttpClient } from '@angular/common/http';
import { Service, inject } from '@angular/core';
import { firstValueFrom } from 'rxjs';

/** Las peticiones que hace una acción. Para mostrar datos se usa httpResource. */
@Service()
export class Api {
  private readonly http = inject(HttpClient);

  get<T>(path: string, params: Record<string, string | number> = {}): Promise<T> {
    return firstValueFrom(this.http.get<T>(path, { params }));
  }

  post<T = unknown>(path: string, body: unknown = null): Promise<T> {
    return firstValueFrom(this.http.post<T>(path, body));
  }

  put<T = unknown>(path: string, body: unknown): Promise<T> {
    return firstValueFrom(this.http.put<T>(path, body));
  }

  delete(path: string): Promise<unknown> {
    return firstValueFrom(this.http.delete(path));
  }
}

export const messageOf = (e: unknown): string => (e instanceof Error ? e.message : String(e));
