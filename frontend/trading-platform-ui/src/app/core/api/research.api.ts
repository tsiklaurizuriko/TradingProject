import { inject, Injectable } from '@angular/core';
import {
  FundingTakeDesk,
  NewsActivityItem,
  NewsDeskDto,
  NewsOrderItem,
  NewsStatsDto,
  PriceActionOccurrenceDto,
  PriceActionResearchSummaryDto,
  ScalpingCoverageDto,
  ScalpingResearchRunDto,
  ScalpingResearchSummaryDto,
  UnexplainedPumpDesk,
} from '../models/research.models';
import { ApiClient } from './api-client';

@Injectable({ providedIn: 'root' })
export class ResearchApi {
  private readonly api = inject(ApiClient);

  scalping(): Promise<ScalpingResearchSummaryDto> {
    return this.api.get<ScalpingResearchSummaryDto>('/trading/research/scalping');
  }

  newsDesk(): Promise<NewsDeskDto> {
    return this.api.get<NewsDeskDto>('/trading/research/news');
  }

  newsOrders(): Promise<NewsOrderItem[]> {
    return this.api.get<NewsOrderItem[]>('/trading/research/news/orders');
  }

  newsStats(days: number): Promise<NewsStatsDto> {
    return this.api.get<NewsStatsDto>('/trading/research/news/stats', { days });
  }

  newsActivity(take: number): Promise<NewsActivityItem[]> {
    return this.api.get<NewsActivityItem[]>('/trading/research/news/activity', { take });
  }

  pumpShorts(): Promise<UnexplainedPumpDesk> {
    return this.api.get<UnexplainedPumpDesk>('/trading/research/pump-shorts');
  }

  fundingTake(): Promise<FundingTakeDesk> {
    return this.api.get<FundingTakeDesk>('/trading/research/funding-take');
  }

  startNewsTrading(): Promise<unknown> {
    return this.api.post('/trading/research/news/start', {});
  }

  stopNewsTrading(): Promise<unknown> {
    return this.api.post('/trading/research/news/stop', {});
  }

  startPumpShorts(): Promise<unknown> {
    return this.api.post('/trading/research/pump-shorts/start', {});
  }

  stopPumpShorts(): Promise<unknown> {
    return this.api.post('/trading/research/pump-shorts/stop', {});
  }

  startFundingTake(): Promise<unknown> {
    return this.api.post('/trading/research/funding-take/start', {});
  }

  stopFundingTake(): Promise<unknown> {
    return this.api.post('/trading/research/funding-take/stop', {});
  }

  scalpingCoverage(): Promise<ScalpingCoverageDto[]> {
    return this.api.get<ScalpingCoverageDto[]>('/trading/research/scalping/coverage');
  }

  scalpingRun(id: string): Promise<ScalpingResearchRunDto> {
    return this.api.get<ScalpingResearchRunDto>(`/trading/research/scalping/runs/${id}`);
  }

  priceAction(): Promise<PriceActionResearchSummaryDto> {
    return this.api.get<PriceActionResearchSummaryDto>('/trading/research/scalping/price-action');
  }

  priceActionOccurrences(): Promise<PriceActionOccurrenceDto[]> {
    return this.api.get<PriceActionOccurrenceDto[]>('/trading/research/scalping/price-action/occurrences');
  }
}
