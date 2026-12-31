import { inject, Injectable } from '@angular/core';
import { KlineBarDto, MarketQuoteDto } from '../models/market.models';
import { PerformanceDto, PortfolioDto, SystemHealthDto } from '../models/trading.models';
import { ApiClient } from './api-client';

@Injectable({ providedIn: 'root' })
export class OverviewApi {
  private readonly api = inject(ApiClient);

  getOverview(): Promise<PortfolioDto> {
    return this.api.get<PortfolioDto>('/trading/overview');
  }

  getMarkets(): Promise<MarketQuoteDto[]> {
    return this.api.get<MarketQuoteDto[]>('/trading/markets');
  }

  getHealth(): Promise<SystemHealthDto> {
    return this.api.get<SystemHealthDto>('/system/health');
  }

  getKlines(symbol: string, interval: string, limit = 240): Promise<KlineBarDto[]> {
    return this.api.get<KlineBarDto[]>('/trading/klines', { symbol, interval, limit });
  }

  getPerformance(mode: string): Promise<PerformanceDto> {
    return this.api.get<PerformanceDto>('/trading/performance', { mode });
  }
}
