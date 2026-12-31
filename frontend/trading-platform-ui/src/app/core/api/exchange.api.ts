import { inject, Injectable } from '@angular/core';
import { ExchangeConnectionDto } from '../models/trading.models';
import { ApiClient } from './api-client';

@Injectable({ providedIn: 'root' })
export class ExchangeApi {
  private readonly api = inject(ApiClient);

  status(): Promise<ExchangeConnectionDto> {
    return this.api.get<ExchangeConnectionDto>('/trading/exchange/status');
  }

  saveCredentials(apiKey: string, apiSecret: string): Promise<ExchangeConnectionDto> {
    return this.api.post<ExchangeConnectionDto>('/trading/exchange/credentials', { apiKey, apiSecret });
  }
}
