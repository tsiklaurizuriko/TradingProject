import { Component, computed, effect, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { TradingService } from '../../core/trading/trading.service';
import {
  BacktestResultDto,
  formatTime,
  money,
  pnlClass,
  signedMoney,
} from '../../core/trading/trading.models';
import { ListQuery, timeValue } from '../../shared/lists/list-query';
import { SortBtnComponent } from '../../shared/lists/list-tools';
import { ToastService } from '../../core/ui/toast.service';

@Component({
  selector: 'app-backtesting-page',
  imports: [FormsModule, SortBtnComponent],
  template: `
    <section class="split-2">
      <aside class="panel">
        <h2>Configuration</h2>
        <div class="form" style="max-width:none">
          <label class="field">Coin
            <select [(ngModel)]="symbol">
              @for (row of coins(); track row.symbol) {
                <option [value]="row.symbol">{{ row.symbol }} · {{ row.displayName }}</option>
              }
            </select>
          </label>
          <label class="field">Timeframe
            <select [(ngModel)]="timeframe">
              <option value="5m">5m</option>
              <option value="15m">15m</option>
              <option value="1h">1h</option>
              <option value="1d">1d</option>
            </select>
          </label>
          <label class="field">Strategy
            <select [(ngModel)]="strategyId">
              @for (row of trading.strategies(); track row.id) {
                <option [value]="row.id">{{ row.name }} · v{{ row.version }}</option>
              }
            </select>
          </label>
          <label class="field">From <input type="date" [(ngModel)]="from" /></label>
          <label class="field">To <input type="date" [(ngModel)]="to" /></label>
          <label class="field">Initial capital <input type="number" [(ngModel)]="capital" /></label>
          <label class="field">Fees % <input type="number" step="0.01" [(ngModel)]="fees" /></label>
          <label class="field">Slippage % <input type="number" step="0.01" [(ngModel)]="slippage" /></label>
          <button class="btn accent" type="button" [disabled]="busy() || !strategyId" (click)="run()">
            {{ busy() ? 'Running…' : 'Run backtest' }}
          </button>
        </div>
      </aside>
      <section class="panel">
        <h2>Results</h2>
        @if (result(); as row) {
          <p class="tiny" style="margin:0 0 12px">{{ row.strategyName }} v{{ row.strategyVersion }} · {{ row.symbol }} · {{ row.timeframe }} · {{ row.barsUsed }} bars</p>
          <div class="kpi-row">
            <article class="card"><div class="metric-label">Net Profit</div><div class="metric-value" [class]="pnlCls(row.netProfit)">{{ signed(row.netProfit) }}</div></article>
            <article class="card"><div class="metric-label">Return</div><div class="metric-value" [class]="pnlCls(row.returnPercent)">{{ pct(row.returnPercent) }}</div></article>
            <article class="card"><div class="metric-label">Win Rate</div><div class="metric-value">{{ pct(row.winRate) }}</div></article>
            <article class="card"><div class="metric-label">Max Drawdown</div><div class="metric-value" [class]="row.maximumDrawdown ? 'pnl-neg' : ''">{{ pct(-Math.abs(row.maximumDrawdown)) }}</div></article>
          </div>
          <div class="kpi-row" style="margin-top:12px">
            <article class="card"><div class="metric-label">Trades</div><div class="metric-value">{{ row.numberOfTrades }}</div></article>
            <article class="card"><div class="metric-label">Profit factor</div><div class="metric-value">{{ money(row.profitFactor, 2) }}</div></article>
            <article class="card"><div class="metric-label">Fees</div><div class="metric-value">{{ money(row.feesPaid) }}</div></article>
            <article class="card"><div class="metric-label">Final equity</div><div class="metric-value">{{ money(row.finalBalance) }}</div></article>
          </div>
          @if (row.trades.length === 0) {
            <p class="empty-state">No trades in this window. The engine ran, but entry conditions were not met.</p>
          } @else {
            <div class="table-scroll" style="max-height:360px;margin-top:16px">
              <table class="data-table">
                <thead>
                  <tr>
                    <th><app-sort-btn column="opened" [query]="tradeQuery">Opened</app-sort-btn></th>
                    <th><app-sort-btn column="closed" [query]="tradeQuery">Closed</app-sort-btn></th>
                    <th class="num"><app-sort-btn column="qty" [query]="tradeQuery" align="end">Qty</app-sort-btn></th>
                    <th class="num"><app-sort-btn column="entry" [query]="tradeQuery" align="end">Entry</app-sort-btn></th>
                    <th class="num"><app-sort-btn column="exit" [query]="tradeQuery" align="end">Exit</app-sort-btn></th>
                    <th class="num"><app-sort-btn column="pnl" [query]="tradeQuery" align="end">PnL</app-sort-btn></th>
                    <th><app-sort-btn column="reason" [query]="tradeQuery">Reason</app-sort-btn></th>
                  </tr>
                </thead>
                <tbody>
                  @for (trade of visibleTrades(); track $index) {
                    <tr>
                      <td>{{ formatTime(trade.openedAt) }}</td>
                      <td>{{ formatTime(trade.closedAt) }}</td>
                      <td class="num">{{ money(trade.quantity, 4) }}</td>
                      <td class="num">{{ money(trade.entryPrice, 4) }}</td>
                      <td class="num">{{ money(trade.exitPrice, 4) }}</td>
                      <td class="num" [class]="pnlCls(trade.pnL)">{{ signed(trade.pnL) }}</td>
                      <td>{{ trade.reason }}</td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          }
        } @else {
          <p class="empty-state">Run a backtest to see net profit, win rate, drawdown, and fills from Binance history.</p>
        }
      </section>
    </section>
  `,
})
export class BacktestingPage {
  readonly trading = inject(TradingService);
  private readonly toast = inject(ToastService);
  readonly money = money;
  readonly formatTime = formatTime;
  readonly Math = Math;
  symbol = 'BTCUSDT';
  timeframe = '1h';
  strategyId = '';
  from = dateInput(daysAgo(90));
  to = dateInput(new Date());
  capital = 10000;
  fees = 0.04;
  slippage = 0.02;
  readonly busy = signal(false);
  readonly result = signal<BacktestResultDto | null>(null);
  readonly tradeQuery = new ListQuery();
  readonly visibleTrades = computed(() =>
    this.tradeQuery.apply(
      this.result()?.trades ?? [],
      (trade) => [trade.reason, trade.pnL],
      {
        opened: (trade) => timeValue(trade.openedAt),
        closed: (trade) => timeValue(trade.closedAt),
        qty: (trade) => trade.quantity,
        entry: (trade) => trade.entryPrice,
        exit: (trade) => trade.exitPrice,
        pnl: (trade) => trade.pnL,
        reason: (trade) => trade.reason,
      },
    ),
  );
  readonly coins = computed(() => {
    const rows = this.trading.markets();
    if (rows.length) {
      return rows.map((row) => ({ symbol: row.symbol, displayName: row.displayName }));
    }
    return this.trading.tickers().map((row) => ({ symbol: row.symbol, displayName: row.displayName }));
  });

  constructor() {
    void this.trading.refreshCatalog();
    void this.trading.refreshRisk();
    void this.trading.refreshMarkets();
    effect(() => {
      const first = this.trading.strategies()[0];
      if (first && !this.strategyId) {
        this.strategyId = first.id;
      }
    });
  }

  signed(value: number): string {
    return signedMoney(value);
  }

  pct(value: number): string {
    return `${value >= 0 ? '' : ''}${value.toFixed(2)}%`;
  }

  pnlCls(value: number): string {
    return pnlClass(value);
  }

  selectedStrategyRisk(): { riskPerTradePercent?: number; maxLeverage?: number } | undefined {
    return this.trading.strategies().find((row) => row.id === this.strategyId);
  }

  async run(): Promise<void> {
    const symbol = this.symbol.trim().toUpperCase();
    if (!this.strategyId) {
      this.toast.show('Pick a strategy', 'Save a strategy first, then run the replay.', 'error');
      return;
    }
    this.busy.set(true);
    try {
      const row = await this.trading.runBacktest({
        strategyId: this.strategyId,
        symbol,
        timeframe: this.timeframe,
        from: `${this.from}T00:00:00.000Z`,
        to: `${this.to}T23:59:59.000Z`,
        initialCapital: Number(this.capital),
        riskPercent: this.selectedStrategyRisk()?.riskPerTradePercent ?? 0.5,
        leverage: this.selectedStrategyRisk()?.maxLeverage ?? 2,
        feesPercent: Number(this.fees),
        slippagePercent: Number(this.slippage),
      });
      this.result.set(row);
      this.toast.show(
        'Backtest finished',
        `${row.numberOfTrades} trades · ${signedMoney(row.netProfit)} · ${row.barsUsed} bars`,
        'success',
      );
    } catch (error) {
      this.toast.show('Backtest blocked', apiMessage(error), 'error');
    } finally {
      this.busy.set(false);
    }
  }
}

function daysAgo(days: number): Date {
  const date = new Date();
  date.setUTCDate(date.getUTCDate() - days);
  return date;
}

function dateInput(date: Date): string {
  return date.toISOString().slice(0, 10);
}

function apiMessage(error: unknown): string {
  const http = error as { status?: number; message?: string; error?: unknown };
  if (http.status === 0 || http.status === 502 || http.status === 504) {
    return 'API is not running on port 5080. Start or restart the backend, then run again.';
  }
  const body = http.error;
  if (typeof body === 'string') {
    const trimmed = body.trim();
    if (trimmed && !trimmed.startsWith('<')) {
      return trimmed;
    }
  }
  if (body && typeof body === 'object') {
    const payload = body as {
      message?: string;
      Message?: string;
      title?: string;
      Title?: string;
      errors?: Record<string, string[] | undefined>;
    };
    const firstError = payload.errors
      ? Object.values(payload.errors).flat().find((row) => !!row)
      : null;
    return payload.message || payload.Message || firstError || payload.title || payload.Title || 'Could not run this backtest.';
  }
  return http.message || 'Could not run this backtest.';
}
