import { HttpClient, HttpParams } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { environment } from '../../../environments/environment';

export type ApiQuery = Record<string, string | number | boolean>;

@Injectable({ providedIn: 'root' })
export class ApiClient {
  private readonly http = inject(HttpClient);

  get<T>(path: string, params?: ApiQuery): Promise<T> {
    return firstValueFrom(this.http.get<T>(this.url(path), params ? { params: this.toParams(params) } : {}));
  }

  post<T>(path: string, body: unknown = {}): Promise<T> {
    return firstValueFrom(this.http.post<T>(this.url(path), body));
  }

  put<T>(path: string, body: unknown): Promise<T> {
    return firstValueFrom(this.http.put<T>(this.url(path), body));
  }

  private url(path: string): string {
    return `${environment.apiBaseUrl}${path.startsWith('/') ? path : `/${path}`}`;
  }

  private toParams(params: ApiQuery): HttpParams {
    let next = new HttpParams();
    for (const [key, value] of Object.entries(params)) {
      next = next.set(key, String(value));
    }
    return next;
  }
}

export function readApiMessage(
  error: unknown,
  fallback = 'Request failed.',
  apiDownMessage = 'API is not running. Restart the backend, then try again.',
): string {
  const http = error as { status?: number; message?: string; error?: unknown };
  if (http.status === 0 || http.status === 502 || http.status === 504) {
    return apiDownMessage;
  }
  const body = http.error;
  if (typeof body === 'string') {
    const trimmed = body.trim();
    if (trimmed && !trimmed.startsWith('<')) {
      return trimmed;
    }
  }
  if (body && typeof body === 'object') {
    const payload = body as {
      message?: string;
      Message?: string;
      title?: string;
      Title?: string;
      errors?: Record<string, string[] | undefined>;
    };
    const firstError = payload.errors
      ? Object.values(payload.errors).flat().find((row) => !!row)
      : null;
    const extracted = payload.message || payload.Message || firstError || payload.title || payload.Title;
    if (extracted) {
      return extracted;
    }
  }
  if (error instanceof Error && error.message) {
    return error.message;
  }
  return http.message || fallback;
}
