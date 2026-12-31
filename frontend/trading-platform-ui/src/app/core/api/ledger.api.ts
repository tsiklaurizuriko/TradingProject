import { inject, Injectable } from '@angular/core';
import { OrderDto, TradeDto } from '../models/ledger';
import { PositionDto } from '../models/positions';
import { ApiClient } from './api-client';

@Injectable({ providedIn: 'root' })
export class LedgerApi {
  private readonly api = inject(ApiClient);

  listOrders(): Promise<OrderDto[]> {
    return this.api.get<OrderDto[]>('/trading/orders');
  }

  listPositions(): Promise<PositionDto[]> {
    return this.api.get<PositionDto[]>('/trading/positions');
  }

  async closePosition(positionId: string): Promise<void> {
    try {
      await this.api.post<void>(`/trading/positions/${positionId}/close`, {});
    } catch (error) {
      throw new Error(closeMessage(error));
    }
  }

  listTrades(): Promise<TradeDto[]> {
    return this.api.get<TradeDto[]>('/trading/trades');
  }
}

function closeMessage(error: unknown): string {
  const http = error as { status?: number; error?: { message?: string } | string };
  if (http.status === 0 || http.status === 502 || http.status === 504) {
    return 'API is not running. Restart the backend, then try again.';
  }
  if (typeof http.error === 'string' && http.error.trim() && !http.error.trim().startsWith('<')) {
    return http.error.trim();
  }
  if (http.error && typeof http.error === 'object' && http.error.message) {
    return http.error.message;
  }
  return error instanceof Error ? error.message : 'Could not close this position.';
}
