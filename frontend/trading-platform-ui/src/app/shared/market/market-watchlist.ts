import { Component, computed, inject, input, output, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { MarketQuoteDto, SignalDto, TickerDto, compact, formatTime, pct, pnlClass, price, signalLabel } from '../../core/trading/trading.models';
import { UiStateService } from '../../core/ui/ui-state.service';
import { ListQuery, timeValue } from '../lists/list-query';
import { SortBtnComponent } from '../lists/list-tools';

@Component({
  selector: 'app-market-watchlist',
  imports: [RouterLink, SortBtnComponent],
  template: `
    <section class="panel panel-fill compact">
      <div class="watch-head-wrap">
        <div class="section-head" style="margin:0">
          <h2>Market Watch</h2>
          <a class="tiny" routerLink="/scanner">View all</a>
        </div>
        <div class="tabs" role="tablist">
          <button type="button" [class.is-on]="tab() === 'top'" (click)="tab.set('top')">Ranked</button>
          <button type="button" [class.is-on]="tab() === 'watch'" (click)="tab.set('watch')">Watchlist</button>
          <button type="button" [class.is-on]="tab() === 'signals'" (click)="tab.set('signals')">Signals</button>
        </div>
      </div>
      @if (tab() === 'signals') {
        <div class="watch-row watch-head is-signal">
          <app-sort-btn column="time" [query]="signalList">Time</app-sort-btn>
          <app-sort-btn column="symbol" [query]="signalList">Coin</app-sort-btn>
          <app-sort-btn column="type" [query]="signalList">Signal</app-sort-btn>
          <app-sort-btn column="price" [query]="signalList" align="end">Price</app-sort-btn>
          <app-sort-btn column="reason" [query]="signalList">Reason</app-sort-btn>
        </div>
        <div class="table-scroll">
          @for (row of visibleSignals(); track row.id) {
            <div class="watch-row is-signal" [class.is-on]="row.symbol === selected()" (click)="select.emit(row.symbol)">
              <span>{{ formatTime(row.timestamp) }}</span>
              <span><strong>{{ coinName(row.symbol) }}</strong></span>
              <span>
                <span class="badge" [class.badge-long]="signalLabel(row.signalType) === 'LONG'" [class.badge-short]="signalLabel(row.signalType) === 'SHORT'" [class.badge-exit]="signalLabel(row.signalType) === 'EXIT'">
                  {{ signalLabel(row.signalType) }}
                </span>
              </span>
              <span class="num">{{ price(row.price) }}</span>
              <span class="tiny reason" [title]="row.reason">{{ row.reason || '—' }}</span>
            </div>
          } @empty {
            <p class="empty-state">No signals yet.</p>
          }
        </div>
      } @else {
        <div class="watch-row watch-head">
          <app-sort-btn column="symbol" [query]="list">Coin</app-sort-btn>
          <app-sort-btn column="price" [query]="list" align="end">Price</app-sort-btn>
          <app-sort-btn column="change" [query]="list" align="end">24h</app-sort-btn>
          <app-sort-btn column="volume" [query]="list" align="end">Volume</app-sort-btn>
          <span></span>
        </div>
        <div class="table-scroll">
          @for (row of visible(); track row.symbol) {
            <div class="watch-row" [class.is-on]="row.symbol === selected()" (click)="select.emit(row.symbol)">
              <span><strong>{{ coinName(row.symbol) }}</strong></span>
              <span class="num">{{ price(row.price) }}</span>
              <span class="num" [class]="pnlClass(row.changePercent24h)">{{ pct(row.changePercent24h) }}</span>
              <span class="num">{{ compact(row.quoteVolume) }}</span>
              <span class="watch-actions">
                <button class="btn sm ghost" type="button" (click)="$event.stopPropagation(); ui.toggleWatch(row.symbol)">
                  {{ watched(row.symbol) ? 'Watched' : 'Watch' }}
                </button>
              </span>
            </div>
          } @empty {
            <p class="empty-state">{{ emptyCoins() }}</p>
          }
        </div>
      }
    </section>
  `,
  styles: [`
    :host { display:flex; flex-direction:column; height:100%; min-height:0; }
    .watch-head-wrap { flex-shrink:0; display:flex; flex-direction:column; justify-content:center; gap:6px; padding-bottom:8px; }
    .tabs { align-self: stretch; }
    .table-scroll { flex:1; min-height:0; overflow:auto; }
    .reason { overflow:hidden; text-overflow:ellipsis; white-space:nowrap; }
    .watch-actions { display:flex; justify-content:flex-end; }
    .watch-actions .btn { height:28px; padding:0 8px; }
  `],
})
export class MarketWatchlistComponent {
  readonly quotes = input<MarketQuoteDto[]>([]);
  readonly tickers = input<TickerDto[]>([]);
  readonly watchlist = input<string[]>([]);
  readonly signals = input<SignalDto[]>([]);
  readonly selected = input('BTCUSDT');
  readonly select = output<string>();
  readonly tab = signal<'top' | 'watch' | 'signals'>('top');
  readonly list = new ListQuery();
  readonly signalList = new ListQuery();
  readonly ui = inject(UiStateService);
  readonly price = price;
  readonly pct = pct;
  readonly compact = compact;
  readonly pnlClass = pnlClass;
  readonly formatTime = formatTime;
  readonly signalLabel = signalLabel;

  readonly merged = computed(() => {
    const bySymbol = new Map(this.quotes().map((item) => [item.symbol, { ...item }]));
    for (const ticker of this.tickers()) {
      const current = bySymbol.get(ticker.symbol);
      if (current) {
        current.price = ticker.price;
      } else {
        bySymbol.set(ticker.symbol, {
          symbol: ticker.symbol,
          displayName: ticker.displayName,
          marketCapRank: ticker.marketCapRank,
          price: ticker.price,
          changePercent24h: 0,
          quoteVolume: 0,
          timestamp: ticker.timestamp,
          highPrice24h: 0,
          lowPrice24h: 0,
          trades24h: 0,
        });
      }
    }
    return [...bySymbol.values()].sort((a, b) => a.marketCapRank - b.marketCapRank);
  });

  readonly scoped = computed(() => {
    const rows = this.merged();
    if (this.tab() === 'watch') {
      return rows.filter((row) => this.watchlist().includes(row.symbol));
    }
    return rows.slice(0, 30);
  });

  readonly visible = computed(() =>
    this.list.apply(
      this.scoped(),
      (row) => [row.symbol, row.displayName],
      {
        symbol: (row) => row.symbol,
        price: (row) => row.price,
        change: (row) => row.changePercent24h,
        volume: (row) => row.quoteVolume,
      },
    ),
  );

  readonly visibleSignals = computed(() =>
    this.signalList.apply(
      [...this.signals()].sort((a, b) => timeValue(b.timestamp) - timeValue(a.timestamp)),
      (row) => [row.symbol, row.signalType, row.reason, signalLabel(row.signalType)],
      {
        time: (row) => timeValue(row.timestamp),
        symbol: (row) => row.symbol,
        type: (row) => signalLabel(row.signalType),
        price: (row) => row.price,
        reason: (row) => row.reason,
      },
    ),
  );

  coinName(symbol: string): string {
    return symbol.replace(/USDT$/i, '');
  }

  watched(symbol: string): boolean {
    return this.watchlist().includes(symbol);
  }

  emptyCoins(): string {
    if (this.tab() === 'watch') {
      return this.watchlist().length ? 'Watched coins are not in the market list yet.' : 'No coins on the watchlist yet. Use Watch on Ranked.';
    }
    return this.quotes().length || this.tickers().length ? 'No coins in this list.' : 'No market data yet.';
  }
}
