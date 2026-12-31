import { Component, computed, inject } from '@angular/core';
import { TradingService } from '../../core/trading/trading.service';
import {
  compact,
  MarketQuoteDto,
  pct,
  pnlClass,
  price,
} from '../../core/trading/trading.models';
import { UiStateService } from '../../core/ui/ui-state.service';
import { ListQuery } from '../../shared/lists/list-query';
import { SortBtnComponent } from '../../shared/lists/list-tools';

@Component({
  selector: 'app-scanner-page',
  imports: [SortBtnComponent],
  template: `
    <section class="panel">
      <table class="data-table">
        <thead>
          <tr>
            <th><app-sort-btn column="rank" [query]="list">#</app-sort-btn></th>
            <th><app-sort-btn column="symbol" [query]="list">Coin</app-sort-btn></th>
            <th class="num"><app-sort-btn column="price" [query]="list" align="end">Price</app-sort-btn></th>
            <th class="num"><app-sort-btn column="change" [query]="list" align="end">24h</app-sort-btn></th>
            <th class="num"><app-sort-btn column="volume" [query]="list" align="end">Quote vol</app-sort-btn></th>
            <th class="num"><app-sort-btn column="score" [query]="list" align="end">Score</app-sort-btn></th>
            <th class="num"><app-sort-btn column="spread" [query]="list" align="end">Spread</app-sort-btn></th>
            <th class="num"><app-sort-btn column="funding" [query]="list" align="end">Funding</app-sort-btn></th>
            <th><app-sort-btn column="eligible" [query]="list">Trade</app-sort-btn></th>
            <th></th>
          </tr>
        </thead>
        <tbody>
          @for (row of rows(); track row.symbol) {
            <tr class="clickable" (click)="ui.setSymbol(row.symbol)">
              <td>{{ row.marketCapRank }}</td>
              <td><strong>{{ row.symbol }}</strong><div class="tiny">{{ row.displayName }}</div></td>
              <td class="num">{{ price(row.price) }}</td>
              <td class="num" [class]="pnlClass(row.changePercent24h)">{{ pct(row.changePercent24h) }}</td>
              <td class="num">{{ compact(row.quoteVolume) }}</td>
              <td class="num">{{ (row.scanScore ?? 0).toFixed(2) }}</td>
              <td class="num">{{ (row.spreadBps ?? 0).toFixed(2) }}</td>
              <td class="num">{{ ((row.fundingRate ?? 0) * 100).toFixed(4) }}%</td>
              <td>{{ row.eligible ? 'Eligible' : 'Watch' }}</td>
              <td><button class="btn sm ghost" type="button" (click)="$event.stopPropagation(); ui.toggleWatch(row.symbol)">{{ ui.watchlist().includes(row.symbol) ? 'Watched' : 'Watch' }}</button></td>
            </tr>
          }
        </tbody>
      </table>
    </section>
  `,
})
export class ScannerPage {
  readonly trading = inject(TradingService);
  readonly ui = inject(UiStateService);
  readonly price = price;
  readonly pct = pct;
  readonly compact = compact;
  readonly pnlClass = pnlClass;
  readonly list = new ListQuery();
  readonly source = computed(() => {
    const q = this.ui.search().trim().toUpperCase();
    const quotes = this.trading.markets();
    const source: MarketQuoteDto[] = quotes.length
      ? quotes
      : this.trading.tickers().map((t) => ({ ...t, changePercent24h: 0, quoteVolume: 0 }));
    if (!q) {
      return source;
    }
    return source.filter((row) => row.symbol.includes(q) || (row.displayName ?? '').toUpperCase().includes(q));
  });
  readonly rows = computed(() =>
    this.list.apply(
      this.source(),
      (row) => [row.symbol, row.displayName],
      {
        rank: (row) => row.marketCapRank,
        symbol: (row) => row.symbol,
        price: (row) => row.price,
        change: (row) => row.changePercent24h,
        volume: (row) => row.quoteVolume,
        score: (row) => row.scanScore ?? 0,
        spread: (row) => row.spreadBps ?? 0,
        funding: (row) => row.fundingRate ?? 0,
        eligible: (row) => (row.eligible ? 1 : 0),
      },
    ),
  );
}
