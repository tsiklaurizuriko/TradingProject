import { inject, Injectable } from '@angular/core';
import { RiskPreviewDto, RiskProfileDto, SaveRiskProfileRequest } from '../models/risk.models';
import { ApiClient } from './api-client';

@Injectable({ providedIn: 'root' })
export class RiskApi {
  private readonly api = inject(ApiClient);

  getProfile(): Promise<RiskProfileDto> {
    return this.api.get<RiskProfileDto>('/trading/risk-profile');
  }

  listProfiles(): Promise<RiskProfileDto[]> {
    return this.api.get<RiskProfileDto[]>('/trading/risk-profiles');
  }

  create(body: SaveRiskProfileRequest): Promise<RiskProfileDto> {
    return this.api.post<RiskProfileDto>('/trading/risk-profiles', body);
  }

  update(id: string, body: SaveRiskProfileRequest): Promise<RiskProfileDto> {
    return this.api.put<RiskProfileDto>(`/trading/risk-profiles/${id}`, body);
  }

  activate(id: string): Promise<RiskProfileDto> {
    return this.api.post<RiskProfileDto>(`/trading/risk-profiles/${id}/activate`, {});
  }

  preview(mode: string, price: number): Promise<RiskPreviewDto> {
    return this.api.get<RiskPreviewDto>('/trading/risk-profiles/preview', { mode, price });
  }
}
