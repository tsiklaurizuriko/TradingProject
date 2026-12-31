import { inject, Injectable } from '@angular/core';
import { BacktestResultDto, RunBacktestRequest } from '../models/research.models';
import { ApiClient } from './api-client';

@Injectable({ providedIn: 'root' })
export class BacktestApi {
  private readonly api = inject(ApiClient);

  run(body: RunBacktestRequest): Promise<BacktestResultDto> {
    return this.api.post<BacktestResultDto>('/trading/backtests', body);
  }
}
