import { Component, DestroyRef, computed, effect, inject, untracked } from '@angular/core';
import { TradingService } from '../../core/trading/trading.service';
import { formatTime, pct, pnlClass, price, signedMoney, signalLabel } from '../../core/trading/trading.models';
import { UiStateService } from '../../core/ui/ui-state.service';
import { TradingChartComponent } from '../../shared/chart/trading-chart';
import { MarketWatchlistComponent } from '../../shared/market/market-watchlist';

@Component({
  selector: 'app-trading-page',
  imports: [TradingChartComponent, MarketWatchlistComponent],
  template: `
    <section class="trading-stack">
      <article class="panel chart-panel">
        <div class="chart-head">
          <div class="chart-id">
            <div class="tiny">{{ coinName() }}</div>
            <div class="price-line">
              <strong>{{ price(quote()?.price) }}</strong>
              <span [class]="pnlClass(change())">{{ change() === null ? '—' : pct(change()) }}</span>
            </div>
          </div>
          <div class="chart-meta">
            @if (latestSignal(); as signal) {
              <span class="badge" [class.badge-long]="signalLabel(signal.signalType) === 'LONG'" [class.badge-short]="signalLabel(signal.signalType) === 'SHORT'" [class.badge-exit]="signalLabel(signal.signalType) === 'EXIT'">
                {{ signalLabel(signal.signalType) }}
              </span>
              <span class="tiny">{{ formatTime(signal.timestamp) }}</span>
            }
            @if (openPosition(); as pos) {
              <span class="tiny" [class]="pnlClass(pos.unrealizedPnL)">{{ pos.side === 'Buy' || pos.side === 'LONG' ? 'LONG' : 'SHORT' }} {{ signedMoney(pos.unrealizedPnL) }}</span>
            }
          </div>
          <div class="chart-tools">
            <button class="btn sm ghost" type="button" (click)="ui.toggleWatch(ui.selectedSymbol())">
              {{ watched() ? 'Watched' : 'Watch' }}
            </button>
            <div class="tf-group">
              @for (tf of timeframes; track tf) {
                <button type="button" [class.is-on]="ui.timeframe() === tf" (click)="setTf(tf)">{{ tf }}</button>
              }
            </div>
          </div>
        </div>
        <app-trading-chart
          [bars]="trading.klines()"
          [positions]="trading.workspacePositions()"
          [trades]="trading.workspaceTrades()"
          [signals]="trading.workspaceSignals()"
          [symbol]="ui.selectedSymbol()"
          [livePrice]="quote()?.price ?? null"
          [emptyText]="trading.chartLoading() ? 'Loading chart…' : 'No candles for this coin.'"
        />
      </article>
      <app-market-watchlist
        class="trading-watch"
        [quotes]="trading.markets()"
        [tickers]="trading.tickers()"
        [watchlist]="ui.watchlist()"
        [signals]="trading.workspaceSignals()"
        [selected]="ui.selectedSymbol()"
        (select)="select($event)"
      />
    </section>
  `,
})
export class TradingPage {
  readonly trading = inject(TradingService);
  readonly ui = inject(UiStateService);
  readonly price = price;
  readonly pct = pct;
  readonly pnlClass = pnlClass;
  readonly signedMoney = signedMoney;
  readonly formatTime = formatTime;
  readonly signalLabel = signalLabel;
  readonly timeframes = ['1m', '5m', '15m', '1h', '4h', '1d'];
  readonly quote = computed(() => this.trading.markets().find((m) => m.symbol === this.ui.selectedSymbol()) ?? this.trading.tickers().find((t) => t.symbol === this.ui.selectedSymbol()));
  readonly latestSignal = computed(() => {
    const bars = this.trading.klines();
    const signal = this.trading.workspaceSignals().find((row) => row.symbol === this.ui.selectedSymbol()) ?? null;
    if (!signal || !bars.length) {
      return null;
    }
    const at = Date.parse(signal.timestamp);
    const first = bars[0].time * 1000;
    return Number.isFinite(at) && at >= first ? signal : null;
  });
  readonly openPosition = computed(() => this.trading.workspacePositions().find((row) => row.symbol === this.ui.selectedSymbol()) ?? null);
  readonly watched = computed(() => this.ui.watchlist().includes(this.ui.selectedSymbol()));

  constructor() {
    effect(() => {
      const symbol = this.ui.selectedSymbol();
      const timeframe = this.ui.timeframe();
      untracked(() => void this.trading.loadKlines(symbol, timeframe));
    });
    const klines = setInterval(() => {
      void this.trading.loadKlines(this.ui.selectedSymbol(), this.ui.timeframe());
    }, 20_000);
    const markets = setInterval(() => {
      void this.trading.refreshMarkets();
    }, 30_000);
    inject(DestroyRef).onDestroy(() => {
      clearInterval(klines);
      clearInterval(markets);
    });
  }

  coinName(): string {
    return this.ui.selectedSymbol().replace(/USDT$/i, '');
  }

  change(): number | null {
    const q = this.quote();
    if (q && 'changePercent24h' in q && typeof q.changePercent24h === 'number') {
      return q.changePercent24h;
    }
    return null;
  }

  async select(symbol: string): Promise<void> {
    this.ui.setSymbol(symbol);
  }

  async setTf(tf: string): Promise<void> {
    this.ui.setTimeframe(tf);
  }
}
