import { Component, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { AuthService } from '../../core/auth/auth.service';
import { TradingService } from '../../core/trading/trading.service';
import { SaveRiskProfileRequest } from '../../core/trading/trading.models';
import { ToastService } from '../../core/ui/toast.service';

interface RiskDraft {
  riskPerTradePercent: number;
  stopLossPercent: number;
  takeProfitPercent: number;
  maxLeverage: number;
  maxDailyLossPercent: number;
  maxPortfolioRiskPercent: number;
  maxSimultaneousPositions: number;
  maxConsecutiveLosses: number;
  cooldownMinutes: number;
  minimumLiquidationSafetyBufferPercent: number;
  allowLive: boolean;
}

function toRiskRequest(form: RiskDraft): SaveRiskProfileRequest {
  return {
    riskPerTradePercent: Number(form.riskPerTradePercent),
    stopLossPercent: Number(form.stopLossPercent),
    takeProfitPercent: Number(form.takeProfitPercent),
    maxLeverage: Number(form.maxLeverage),
    maxDailyLossPercent: Number(form.maxDailyLossPercent),
    maxPortfolioRiskPercent: Number(form.maxPortfolioRiskPercent),
    maxSimultaneousPositions: Number(form.maxSimultaneousPositions),
    maxConsecutiveLosses: Number(form.maxConsecutiveLosses),
    cooldownMinutes: Number(form.cooldownMinutes),
    minimumLiquidationSafetyBufferPercent: Number(form.minimumLiquidationSafetyBufferPercent),
    allowLive: form.allowLive,
  };
}

@Component({
  selector: 'app-risk-page',
  imports: [FormsModule],
  styleUrl: './risk.page.scss',
  template: `
    <div class="risk-page">
      <header class="risk-head">
        <h1>Strategy risk</h1>
      </header>
      <div class="risk-list">
        @for (row of trading.strategies(); track row.id) {
          <article class="risk-card">
            <div class="risk-card-head">
              <div class="risk-card-title">
                <strong>{{ row.name }}</strong>
                <span class="chip">{{ row.timeframe }}</span>
              </div>
              <button class="btn sm" type="button" [class.secondary]="!dirty(row.id)" [class.accent]="dirty(row.id)" [disabled]="busy() || !dirty(row.id) || !auth.isOperator()" [attr.title]="auth.isOperator() ? null : 'Operator role required'" (click)="save(row)">Save</button>
            </div>
            <div class="risk-fields">
              <label>Risk %<input type="number" step="0.1" [ngModel]="draftOf(row).riskPerTradePercent" (ngModelChange)="patch(row, 'riskPerTradePercent', $event)" /></label>
              <label>Stop %<input type="number" step="0.1" [ngModel]="draftOf(row).stopLossPercent" (ngModelChange)="patch(row, 'stopLossPercent', $event)" /></label>
              <label>Take %<input type="number" step="0.1" [ngModel]="draftOf(row).takeProfitPercent" (ngModelChange)="patch(row, 'takeProfitPercent', $event)" /></label>
              <label>Leverage<input type="number" step="1" [ngModel]="draftOf(row).maxLeverage" (ngModelChange)="patch(row, 'maxLeverage', $event)" /></label>
              <label>Positions<input type="number" step="1" [ngModel]="draftOf(row).maxSimultaneousPositions" (ngModelChange)="patch(row, 'maxSimultaneousPositions', $event)" /></label>
              <label>Loss streak<input type="number" step="1" [ngModel]="draftOf(row).maxConsecutiveLosses" (ngModelChange)="patch(row, 'maxConsecutiveLosses', $event)" /></label>
              <label>Cooldown<input type="number" step="1" [ngModel]="draftOf(row).cooldownMinutes" (ngModelChange)="patch(row, 'cooldownMinutes', $event)" /></label>
            </div>
          </article>
        }
      </div>
    </div>
  `,
})
export class RiskPage {
  readonly trading = inject(TradingService);
  readonly auth = inject(AuthService);
  private readonly toast = inject(ToastService);
  readonly drafts = signal<Record<string, RiskDraft>>({});
  readonly busy = signal(false);

  constructor() {
    void this.trading.refreshCatalog();
  }

  draftOf(row: {
    id: string;
    riskProfileId?: string | null;
    riskPerTradePercent?: number;
    stopLossPercent?: number;
    takeProfitPercent?: number;
    maxLeverage?: number;
    maxSimultaneousPositions?: number;
    maxConsecutiveLosses?: number;
    cooldownMinutes?: number;
  }): RiskDraft {
    const existing = this.drafts()[row.id];
    if (existing) {
      return existing;
    }
    // Fields this page does not edit must round-trip from the stored profile, or a save would reset them.
    const stored = this.trading.riskProfiles().find((profile) => profile.id === row.riskProfileId);
    return {
      riskPerTradePercent: stored?.riskPerTradePercent ?? row.riskPerTradePercent ?? 0.5,
      stopLossPercent: stored?.stopLossPercent ?? row.stopLossPercent ?? 2,
      takeProfitPercent: stored?.takeProfitPercent ?? row.takeProfitPercent ?? 4,
      maxLeverage: stored?.maxLeverage ?? row.maxLeverage ?? 3,
      maxDailyLossPercent: stored?.maxDailyLossPercent ?? 0,
      maxPortfolioRiskPercent: stored?.maxPortfolioRiskPercent ?? 4,
      maxSimultaneousPositions: stored?.maxSimultaneousPositions ?? row.maxSimultaneousPositions ?? 5,
      maxConsecutiveLosses: stored?.maxConsecutiveLosses ?? row.maxConsecutiveLosses ?? 5,
      cooldownMinutes: stored?.cooldownMinutes ?? row.cooldownMinutes ?? 30,
      minimumLiquidationSafetyBufferPercent: stored?.minimumLiquidationSafetyBufferPercent ?? 1,
      allowLive: stored?.allowLive ?? false,
    };
  }

  dirty(id: string): boolean {
    return !!this.drafts()[id];
  }

  patch(row: { id: string; riskProfileId?: string | null; riskPerTradePercent?: number; stopLossPercent?: number; takeProfitPercent?: number; maxLeverage?: number }, key: keyof RiskDraft, value: number): void {
    const next = { ...this.draftOf(row), [key]: Number(value) };
    this.drafts.update((map) => ({ ...map, [row.id]: next }));
  }

  async save(row: { id: string; riskProfileId?: string | null; name: string; riskPerTradePercent?: number; stopLossPercent?: number; takeProfitPercent?: number; maxLeverage?: number }): Promise<void> {
    const id = row.riskProfileId;
    if (!id) {
      this.toast.show('Risk missing', row.name + ' has no risk row yet. Restart the API so the seed can attach one.', 'error', 'risk');
      return;
    }
    this.busy.set(true);
    try {
      await this.trading.updateRiskProfile(id, toRiskRequest(this.draftOf(row)));
      await this.trading.refreshCatalog();
      this.drafts.update((map) => {
        const next = { ...map };
        delete next[row.id];
        return next;
      });
      this.toast.show('Risk saved', row.name + ' will size the next entry.', 'success', 'risk');
    } catch {
      this.toast.show('Save blocked', 'Could not save this strategy risk.', 'error', 'risk');
    } finally {
      this.busy.set(false);
    }
  }
}
