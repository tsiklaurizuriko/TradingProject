import { inject, Injectable } from '@angular/core';
import {
  CrossSectionalReversalStatusDto,
  PriceActionArmDto,
  SaveStrategyRequest,
  SetPriceActionArmRequest,
  StrategyDto,
  StrategyPreviewDto,
} from '../models/strategy.models';
import { ApiClient } from './api-client';

@Injectable({ providedIn: 'root' })
export class StrategiesApi {
  private readonly api = inject(ApiClient);

  list(): Promise<StrategyDto[]> {
    return this.api.get<StrategyDto[]>('/trading/strategies');
  }

  create(body: SaveStrategyRequest): Promise<StrategyDto> {
    return this.api.post<StrategyDto>('/trading/strategies', body);
  }

  update(id: string, body: SaveStrategyRequest): Promise<StrategyDto> {
    return this.api.put<StrategyDto>(`/trading/strategies/${id}`, body);
  }

  setEnabled(id: string, enabled: boolean): Promise<StrategyDto> {
    return this.api.put<StrategyDto>(`/trading/strategies/${id}/enabled`, { enabled });
  }

  preview(id: string, symbol: string, limit = 80): Promise<StrategyPreviewDto> {
    return this.api.get<StrategyPreviewDto>(`/trading/strategies/${id}/preview`, { symbol, limit });
  }

  priceActionArm(): Promise<PriceActionArmDto> {
    return this.api.get<PriceActionArmDto>('/trading/price-action/arm');
  }

  setPriceActionArm(body: SetPriceActionArmRequest): Promise<PriceActionArmDto> {
    return this.api.put<PriceActionArmDto>('/trading/price-action/arm', body);
  }

  crossSectionalReversal(): Promise<CrossSectionalReversalStatusDto> {
    return this.api.get<CrossSectionalReversalStatusDto>('/strategies/cross-sectional-reversal');
  }
}
