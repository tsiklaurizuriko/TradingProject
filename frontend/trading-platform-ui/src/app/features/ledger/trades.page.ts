import { Component, computed, inject } from '@angular/core';
import { TradingService } from '../../core/trading/trading.service';
import {
  TradeDto,
  feeText,
  formatTime,
  holdDuration,
  isLongSide,
  modeBadge,
  pct,
  pnlClass,
  price,
  qty,
  sideLabel,
  signedMoney,
  tradeStrategyName,
} from '../../core/trading/trading.models';
import { ListQuery, timeValue } from '../../shared/lists/list-query';
import { SortBtnComponent } from '../../shared/lists/list-tools';
import { EmptyStateComponent } from '../../shared/ui/ui-kit';

@Component({
  selector: 'app-trades-page',
  imports: [EmptyStateComponent, SortBtnComponent],
  template: `
    <section class="panel">
      @if (rows().length === 0) {
        <app-empty-state title="No trades yet" />
      } @else {
        <table class="data-table">
          <thead>
            <tr>
              <th><app-sort-btn column="opened" [query]="list">Opened</app-sort-btn></th>
              <th><app-sort-btn column="closed" [query]="list">Closed</app-sort-btn></th>
              <th><app-sort-btn column="hold" [query]="list">Duration</app-sort-btn></th>
              <th><app-sort-btn column="symbol" [query]="list">Coin</app-sort-btn></th>
              <th><app-sort-btn column="strategy" [query]="list">Strategy</app-sort-btn></th>
              <th><app-sort-btn column="side" [query]="list">Side</app-sort-btn></th>
              <th class="num"><app-sort-btn column="qty" [query]="list" align="end">Closed Vol</app-sort-btn></th>
              <th class="num"><app-sort-btn column="entry" [query]="list" align="end">Entry</app-sort-btn></th>
              <th class="num"><app-sort-btn column="exit" [query]="list" align="end">Avg Close</app-sort-btn></th>
              <th class="num"><app-sort-btn column="pnl" [query]="list" align="end">Realized PnL</app-sort-btn></th>
              <th class="num"><app-sort-btn column="pnlPct" [query]="list" align="end">PnL %</app-sort-btn></th>
              <th class="num"><app-sort-btn column="fee" [query]="list" align="end">Fee</app-sort-btn></th>
              <th><app-sort-btn column="mode" [query]="list">Mode</app-sort-btn></th>
              <th><app-sort-btn column="status" [query]="list">Status</app-sort-btn></th>
            </tr>
          </thead>
          <tbody>
            @for (row of rows(); track row.id) {
              <tr>
                <td>{{ formatTime(row.openedAt) }}</td>
                <td>{{ formatTime(row.closedAt) }}</td>
                <td>{{ holdDuration(row.openedAt, row.closedAt) }}</td>
                <td>{{ row.symbol }}</td>
                <td>{{ strategyOf(row) }}</td>
                <td><span class="badge" [class.badge-long]="isLongSide(row.side)" [class.badge-short]="!isLongSide(row.side)">{{ sideLabel(row.side) }}</span></td>
                <td class="num">{{ qty(row.quantity) }}</td>
                <td class="num">{{ price(row.entryPrice) }}</td>
                <td class="num">{{ price(row.exitPrice) }}</td>
                <td class="num" [class]="pnlClass(row.exitPrice == null ? null : row.pnL)">{{ row.exitPrice == null ? '—' : signedMoney(row.pnL) }}</td>
                <td class="num" [class]="pnlClass(row.exitPrice == null ? null : row.pnLPercent)">{{ row.exitPrice == null ? '—' : pct(row.pnLPercent) }}</td>
                <td class="num">{{ feeText(row.fees, row.feeStatus, row.feeAsset) }}</td>
                <td><span class="badge" [class]="modeBadge(trading.workspace())">{{ trading.workspace() }}</span></td>
                <td>{{ row.closedAt ? 'Closed' : 'Open' }}</td>
              </tr>
            }
          </tbody>
        </table>
      }
    </section>
  `,
})
export class TradesPage {
  readonly trading = inject(TradingService);
  readonly formatTime = formatTime;
  readonly holdDuration = holdDuration;
  readonly isLongSide = isLongSide;
  readonly sideLabel = sideLabel;
  readonly qty = qty;
  readonly price = price;
  readonly signedMoney = signedMoney;
  readonly pnlClass = pnlClass;
  readonly feeText = feeText;
  readonly pct = pct;
  readonly modeBadge = modeBadge;
  readonly list = new ListQuery();

  strategyOf(row: TradeDto): string {
    return tradeStrategyName(row, this.trading.bots()) || '—';
  }

  constructor() {
    void this.trading.loadLedgerBook();
  }
  readonly rows = computed(() =>
    this.list.apply(
      this.trading.workspaceTrades().filter((row) => !!row.closedAt),
      (row) => [row.symbol, this.strategyOf(row), sideLabel(row.side), row.closedAt ? 'Closed' : 'Open'],
      {
        opened: (row) => timeValue(row.openedAt),
        closed: (row) => timeValue(row.closedAt),
        hold: (row) => timeValue(row.closedAt) - timeValue(row.openedAt),
        symbol: (row) => row.symbol,
        strategy: (row) => this.strategyOf(row),
        side: (row) => sideLabel(row.side),
        qty: (row) => row.quantity,
        entry: (row) => row.entryPrice,
        exit: (row) => row.exitPrice,
        pnl: (row) => row.pnL,
        pnlPct: (row) => row.pnLPercent,
        fee: (row) => (row.feeStatus === 'Known' ? row.fees : null),
        mode: () => this.trading.workspace(),
        status: (row) => (row.closedAt ? 'Closed' : 'Open'),
      },
    ),
  );
}
