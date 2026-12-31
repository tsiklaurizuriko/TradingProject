import { Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { TradingService } from '../../core/trading/trading.service';
import { BotDto, FundingTakeDesk, NewsDeskDto, NewsOrderItem, UnexplainedPumpDesk, botBookResult, fundingDeskFigures, hasBotId, isExternalPosition, knownSumNote, knownSumText, money, newsDeskFigures, pct, pnlClass, price, pumpDeskFigures, signedMoney } from '../../core/trading/trading.models';
import { ToastService } from '../../core/ui/toast.service';
import { UiStateService } from '../../core/ui/ui-state.service';
import { TradingChartComponent } from '../../shared/chart/trading-chart';
import { AllocationChartComponent, PnlChartComponent, RiskOverviewComponent } from '../../shared/charts/overview-charts';
import { startDeskPoll } from '../../shared/desk/desk-poll';
import { MarketWatchlistComponent } from '../../shared/market/market-watchlist';
import { LedgerBookComponent } from '../../shared/tables/ledger-book';
import { MetricCardComponent, ConfirmModalComponent } from '../../shared/ui/ui-kit';

@Component({
  selector: 'app-dashboard-page',
  imports: [
    MetricCardComponent,
    TradingChartComponent,
    MarketWatchlistComponent,
    LedgerBookComponent,
    PnlChartComponent,
    AllocationChartComponent,
    RiskOverviewComponent,
    RouterLink,
    ConfirmModalComponent,
  ],
  templateUrl: './dashboard.page.html',
  styleUrl: './dashboard.page.scss',
})
export class DashboardPage {
  readonly trading = inject(TradingService);
  readonly ui = inject(UiStateService);
  private readonly toast = inject(ToastService);
  private readonly router = inject(Router);
  readonly money = money;
  readonly pct = pct;
  readonly price = price;
  readonly signedMoney = signedMoney;
  readonly pnlClass = pnlClass;
  readonly timeframes = ['1m', '5m', '15m', '1h', '4h', '1d'];
  readonly Math = Math;
  readonly busy = signal<false | 'starting' | 'stopping'>(false);
  readonly confirmStartAll = signal(false);
  /** Null until the first successful load. A later failure keeps the last known values. */
  readonly newsDesk = signal<NewsDeskDto | null>(null);
  readonly pumpDesk = signal<UnexplainedPumpDesk | null>(null);
  readonly fundingDesk = signal<FundingTakeDesk | null>(null);
  readonly newsOrders = signal<NewsOrderItem[] | null>(null);
  readonly desksTried = signal(false);
  private deskSeq = 0;
  private deskApplied = 0;
  readonly newsFigures = computed(() => newsDeskFigures(this.newsOrders()));
  readonly pumpFigures = computed(() => pumpDeskFigures(this.pumpDesk()));
  readonly fundingFigures = computed(() => fundingDeskFigures(this.fundingDesk()));
  readonly knownSumText = knownSumText;
  readonly knownSumNote = knownSumNote;
  readonly moneyKnown = computed(() => this.trading.overview() !== null || this.trading.exchange() !== null);
  readonly runningBots = computed(() => this.modeBots().filter((bot) => bot.status === 'Running').length);

  formatUsd(value: number | null | undefined): string {
    if (value === null || value === undefined || Number.isNaN(value)) {
      return '—';
    }
    return `$${money(value)}`;
  }

  displayName(): string {
    const quote = this.selectedQuote();
    return quote && 'displayName' in quote ? quote.displayName : this.ui.selectedSymbol();
  }

  change24h(): number | null {
    const quote = this.selectedQuote();
    if (quote && 'changePercent24h' in quote && typeof quote.changePercent24h === 'number') {
      return quote.changePercent24h;
    }
    return null;
  }

  readonly selectedQuote = computed(() => {
    const symbol = this.ui.selectedSymbol();
    return (
      this.trading.markets().find((item) => item.symbol === symbol) ??
      this.trading.tickers().find((item) => item.symbol === symbol) ??
      this.trading.overview()?.ticker ??
      null
    );
  });

  readonly usedMargin = computed(() => {
    const equity = this.equity();
    const available = this.available();
    const unrealized = this.unrealized();
    return Math.max(0, equity - available - unrealized);
  });

  readonly equity = computed(() => {
    const overview = this.trading.overview();
    const exchange = this.trading.exchange();
    const fromOverview = overview?.liveHasKeys ? overview.liveEquity : null;
    if (fromOverview != null && fromOverview > 0) {
      return fromOverview;
    }
    const usdt =
      (overview?.liveSpotUsdt ?? 0) +
      (overview?.liveFundingUsdt ?? 0) +
      (overview?.liveFuturesUsdt ?? 0);
    if (usdt > 0) {
      return usdt;
    }
    const total = exchange?.totalEquity ?? 0;
    if (total > 0) {
      return total;
    }
    return (exchange?.spotUsdt ?? 0) + (exchange?.fundingUsdt ?? 0) + (exchange?.futuresUsdt ?? 0);
  });

  readonly available = computed(() => {
    const overview = this.trading.overview();
    return overview?.liveAvailable ?? overview?.liveFuturesUsdt ?? this.trading.exchange()?.futuresUsdt ?? this.trading.exchange()?.usdtFree ?? 0;
  });

  readonly liveWalletSub = computed(() => {
    const overview = this.trading.overview();
    const exchange = this.trading.exchange();
    const spot = this.formatUsd(overview?.liveSpotUsdt ?? exchange?.spotUsdt);
    const futures = this.formatUsd(overview?.liveFuturesUsdt ?? exchange?.futuresUsdt);
    const funding = overview?.liveFundingUsdt ?? exchange?.fundingUsdt ?? 0;
    const fundingPart = funding > 0 ? ` · Funding ${this.formatUsd(funding)}` : '';
    return `Spot ${spot} · Futures ${futures}${fundingPart}`;
  });

  readonly unrealized = computed(() => this.trading.overview()?.liveUnrealizedPnL ?? 0);

  readonly todaysPnL = computed(() => this.trading.overview()?.liveTodaysPnL ?? 0);

  readonly modeBots = computed(() => this.trading.workspaceBots());
  readonly modePositions = computed(() => this.trading.workspacePositions());
  readonly modeTrades = computed(() => this.trading.workspaceTrades());
  readonly chartDays = computed(() => {
    const snap = this.trading.performance();
    if (!snap?.days?.length || snap.mode !== this.ui.workspace()) {
      return null;
    }
    return snap.days;
  });
  readonly consecutiveLosses = computed(() => {
    const closed = [...this.modeTrades()]
      .filter((row) => row.closedAt)
      .sort((a, b) => (a.closedAt ?? '').localeCompare(b.closedAt ?? ''))
      .reverse();
    let count = 0;
    for (const row of closed) {
      if ((row.pnL ?? 0) >= 0) {
        break;
      }
      count++;
    }
    return count;
  });
  readonly strategyResults = computed(() => {
    const snap = this.trading.performance();
    if (!snap || snap.mode !== this.ui.workspace() || snap.strategyResults == null) {
      return null;
    }
    return snap.strategyResults;
  });

  readonly riskLocked = computed(() =>
    this.modeBots().some((bot) => {
      const err = (bot.lastError ?? '').toLowerCase();
      return err.includes('risk lock') || err.includes('consecutive loss') || err.includes('entries are locked');
    }),
  );

  readonly botResult = computed(() => {
    const snap = this.trading.performance();
    if (!snap || snap.mode !== this.ui.workspace()) {
      return null;
    }
    return botBookResult(snap.strategyResults);
  });

  /** Closed and open result of every bot. A hand position is not included. */
  readonly botHistory = computed(() => {
    const bot = this.botResult();
    const news = this.newsFigures();
    const pump = this.pumpFigures();
    const funding = this.fundingFigures();
    if (!bot || !news || !pump || !funding) {
      return null;
    }
    const parts = [
      { value: bot.total, pending: 0 },
      news.result,
      pump.result,
      funding.result,
    ];
    const known = parts.filter((part) => part.value != null);
    return {
      value: known.length === 0 ? null : known.reduce((sum, part) => sum + (part.value ?? 0), 0),
      pending: parts.reduce((sum, part) => sum + part.pending, 0),
    };
  });

  constructor() {
    void this.loadChart();
    startDeskPoll(inject(DestroyRef), () => this.loadDesks(), this.trading.desksChanged);
  }

  strategyOpenCount(): number {
    return this.modePositions().filter((row) => (row.quantity ?? 0) > 0 && hasBotId(row.botId) && !isExternalPosition(row)).length;
  }

  deskBadge(on: boolean | undefined, onLabel: string): string {
    if (on === undefined) {
      return this.desksTried() ? 'Unknown' : 'Loading…';
    }
    return on ? onLabel : 'Stopped';
  }

  /** Enter on Start all or Stop all bubbles to the card; only a key on the card itself opens the desk. */
  openByKey(event: Event): void {
    if (event.target !== event.currentTarget) {
      return;
    }
    event.preventDefault();
    void this.router.navigateByUrl('/bots');
  }

  /** Each part keeps its last known value when its own request fails. */
  private async loadDesks(): Promise<void> {
    const seq = ++this.deskSeq;
    const [news, orders, pump, funding] = await Promise.allSettled([
      this.trading.newsDesk(),
      this.trading.newsOrders(),
      this.trading.pumpShorts(),
      this.trading.fundingTake(),
    ]);
    if (seq < this.deskApplied) {
      return;
    }
    this.deskApplied = seq;
    this.desksTried.set(true);
    if (news.status === 'fulfilled') {
      this.newsDesk.set(news.value);
    }
    if (orders.status === 'fulfilled') {
      this.newsOrders.set(orders.value);
    }
    if (pump.status === 'fulfilled') {
      this.pumpDesk.set(pump.value);
    }
    if (funding.status === 'fulfilled') {
      this.fundingDesk.set(funding.value);
    }
  }

  async loadChart(): Promise<void> {
    await this.trading.loadKlines(this.ui.selectedSymbol(), this.ui.timeframe());
  }

  async selectSymbol(symbol: string): Promise<void> {
    this.ui.setSymbol(symbol);
    await this.loadChart();
  }

  async setTimeframe(tf: string): Promise<void> {
    this.ui.setTimeframe(tf);
    await this.loadChart();
  }

  readonly startAllTitle = computed(() => 'Start All Bots');
  readonly startAllMessage = computed(() =>
    `Isolated still allows only one open position per coin. Each bot uses the stop, take, size, and leverage saved on its strategy. Available Balance ${money(this.available())}.`,
  );
  readonly startAllWarning = computed(() =>
    'Real Binance USD-M Isolated orders can fire as soon as a strategy signals. Planned Risk is not a guaranteed maximum loss.',
  );

  requestStartAll(): void {
    if (!this.trading.idleWorkspaceBots().length) {
      this.toast.show('Nothing to start', 'Every bot in this workspace is already running, or none exist yet.', 'info', 'bots');
      return;
    }
    this.confirmStartAll.set(true);
  }

  async startAll(): Promise<void> {
    this.confirmStartAll.set(false);
    this.busy.set('starting');
    try {
      const result = await this.trading.startWorkspaceAll();
      await this.trading.refresh();
      if (result.failed && result.started) {
        this.toast.show(
          'Partial start',
          `${result.started} ${this.ui.workspace()} bot(s) started, ${result.failed} skipped.${result.detail ? ' ' + result.detail : ''}`,
          'error',
          'bots',
        );
      } else if (result.failed) {
      this.toast.show('Start blocked', result.detail || 'Could not start these bots. Check keys, risk, and coin assignment.', 'error', 'bots');
      } else {
        this.toast.show(
          `${this.ui.workspace()} bots started`,
          `${result.started} bot(s) are running in ${this.ui.workspace()} only.`,
          'error',
        );
      }
    } catch {
      this.toast.show('Start failed', 'Could not start bots.', 'error', 'bots');
    } finally {
      this.busy.set(false);
    }
  }

  async stopAll(): Promise<void> {
    this.busy.set('stopping');
    try {
      const result = await this.trading.stopWorkspaceAll();
      await this.trading.refresh();
      if (result.failed && result.stopped) {
        this.toast.show(
          'Partial stop',
          `${result.stopped} bot(s) stopped, ${result.failed} skipped.${result.detail ? ' ' + result.detail : ''}`,
          'info',
          'bots',
        );
      } else if (result.failed) {
        this.toast.show('Stop blocked', result.detail || 'Could not stop these bots.', 'error', 'bots');
      } else {
        this.toast.show(
          'Bots stopped',
          `${result.stopped} ${this.ui.workspace()} bot(s) were stopped. Positions were not closed.`,
          'success',
          'bots',
        );
      }
    } catch {
      this.toast.show('Stop failed', 'Could not stop one or more bots.', 'error', 'bots');
    } finally {
      this.busy.set(false);
    }
  }

  async startBot(bot: BotDto): Promise<void> {
    try {
      await this.trading.startWorkspaceBot(bot);
      await this.trading.refresh();
      this.toast.show('Bot started', `${bot.symbol} is running.`, 'error');
    } catch (error) {
      this.toast.show('Start blocked', error instanceof Error ? error.message : 'Could not start this bot.', 'error');
    }
  }

  async stopBot(bot: BotDto): Promise<void> {
    try {
      await this.trading.stopWorkspaceBot(bot);
      await this.trading.refresh();
      this.toast.show('Bot stopped', `${bot.symbol} was stopped.`, 'success');
    } catch (error) {
      this.toast.show('Stop blocked', error instanceof Error ? error.message : 'Could not stop this bot.', 'error');
    }
  }
}
