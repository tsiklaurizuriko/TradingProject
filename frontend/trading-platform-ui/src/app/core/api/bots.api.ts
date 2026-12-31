import { inject, Injectable } from '@angular/core';
import {
  BotDto,
  CreateBotsResult,
  DeleteBotsResult,
  FlattenAllReport,
  SetBotsActiveResult,
  StartBotsResult,
  StopBotsResult,
} from '../models/trading.models';
import { ApiClient } from './api-client';

@Injectable({ providedIn: 'root' })
export class BotsApi {
  private readonly api = inject(ApiClient);

  create(mode: string, strategyId: string, riskProfileId: string, symbols: string[]): Promise<CreateBotsResult> {
    return this.api.post<CreateBotsResult>('/trading/bots/create', {
      mode,
      strategyId,
      riskProfileId,
      symbols,
    });
  }

  delete(mode: string, ids: string[]): Promise<DeleteBotsResult> {
    return this.api.post<DeleteBotsResult>('/trading/bots/delete', { mode, ids });
  }

  stopAll(mode: string): Promise<StopBotsResult> {
    return this.api.post<StopBotsResult>('/trading/bots/stop-all', { mode });
  }

  startAll(mode: string): Promise<StartBotsResult> {
    return this.api.post<StartBotsResult>('/trading/bots/start-all', { mode });
  }

  stopStrategy(mode: string, strategyId: string): Promise<StopBotsResult> {
    return this.api.post<StopBotsResult>('/trading/bots/stop-strategy', { mode, strategyId });
  }

  setStrategyNotActive(mode: string, strategyId: string, isNotActive: boolean): Promise<SetBotsActiveResult> {
    return this.api.post<SetBotsActiveResult>('/trading/bots/not-active-strategy', {
      mode,
      strategyId,
      isNotActive,
    });
  }

  startStrategy(mode: string, strategyId: string): Promise<StartBotsResult> {
    return this.api.post<StartBotsResult>('/trading/bots/start-strategy', { mode, strategyId });
  }

  startSymbol(
    symbol: string,
    mode: 'Live',
    strategyId?: string,
    riskProfileId?: string,
  ): Promise<BotDto> {
    return this.api.post<BotDto>('/trading/bots/start-symbol', {
      symbol,
      mode,
      strategyId: strategyId || null,
      riskProfileId: riskProfileId || null,
    });
  }

  start(botId: string): Promise<BotDto> {
    return this.api.post<BotDto>(`/trading/bots/${botId}/start`, {});
  }

  stop(botId: string): Promise<BotDto> {
    return this.api.post<BotDto>(`/trading/bots/${botId}/stop`, {});
  }

  flattenAll(): Promise<FlattenAllReport> {
    return this.api.post<FlattenAllReport>('/trading/flatten-all', {});
  }

  emergencyStop(): Promise<void> {
    return this.api.post<void>('/trading/emergency-stop', {});
  }

  list(): Promise<BotDto[]> {
    return this.api.get<BotDto[]>('/trading/bots');
  }
}
