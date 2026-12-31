import { Component, computed, inject } from '@angular/core';
import { TradingService } from '../../core/trading/trading.service';
import { money, signedMoney } from '../../core/trading/trading.models';
import { AllocationChartComponent } from '../../shared/charts/overview-charts';
import { PositionTableComponent, TradeTableComponent } from '../../shared/tables/tables';

@Component({
  selector: 'app-portfolio-page',
  imports: [AllocationChartComponent, PositionTableComponent, TradeTableComponent],
  template: `
    <section class="kpi-row cols-3">
      <article class="card">
        <div class="metric-label">{{ trading.workspace() }} equity</div>
        <div class="metric-value">{{ trading.overview() ? money(equity()) : '—' }}</div>
      </article>
      <article class="card">
        <div class="metric-label">Available</div>
        <div class="metric-value">{{ trading.overview() ? money(available()) : '—' }}</div>
      </article>
      <article class="card">
        <div class="metric-label">Unrealized</div>
        <div class="metric-value" [class]="!trading.overview() ? '' : (unrealized() >= 0) ? 'pnl-pos' : 'pnl-neg'">{{ trading.overview() ? signedMoney(unrealized()) : '—' }}</div>
      </article>
    </section>
    @if (trading.overview()) {
      <app-allocation-chart [availableAbs]="available()" [usedAbs]="used()" [pnlAbs]="unrealized()" />
    }
    <app-position-table [positions]="trading.workspacePositions()" />
    <app-trade-table [trades]="trading.workspaceTrades()" />
  `,
})
export class PortfolioPage {
  readonly trading = inject(TradingService);
  readonly money = money;
  readonly signedMoney = signedMoney;
  readonly equity = computed(() =>
    this.trading.overview()?.liveEquity ?? 0,
  );
  readonly available = computed(() =>
    this.trading.overview()?.liveAvailable ?? 0,
  );
  readonly unrealized = computed(() =>
    this.trading.overview()?.liveUnrealizedPnL ?? 0,
  );
  used(): number {
    return Math.max(0, this.equity() - this.available() - this.unrealized());
  }
}
