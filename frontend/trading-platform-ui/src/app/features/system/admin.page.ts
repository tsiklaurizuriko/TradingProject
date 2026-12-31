import { Component, inject } from '@angular/core';
import { TradingService } from '../../core/trading/trading.service';

@Component({
  selector: 'app-admin-page',
  template: `
    <section class="kpi-row cols-3">
      <article class="card">
        <div class="metric-label">Order submission</div>
        <div class="metric-value">{{ trading.health() ? (trading.health()!.liveTradingEnabled ? 'Enabled' : 'Disabled') : '—' }}</div>
      </article>
      <article class="card">
        <div class="metric-label">Kill switch</div>
        <div class="metric-value">Sidebar</div>
      </article>
    </section>
  `,
})
export class AdminPage {
  readonly trading = inject(TradingService);
}
