import { Injectable, computed, inject, signal } from '@angular/core';
import { Subject } from 'rxjs';
import { UiStateService, WorkspaceMode } from '../ui/ui-state.service';
import { byTimeDesc } from '../../shared/lists/list-query';
import { BacktestApi } from '../api/backtest.api';
import { BotsApi } from '../api/bots.api';
import { ExchangeApi } from '../api/exchange.api';
import { LedgerApi } from '../api/ledger.api';
import { OverviewApi } from '../api/overview.api';
import { ResearchApi } from '../api/research.api';
import { RiskApi } from '../api/risk.api';
import { StrategiesApi } from '../api/strategies.api';
import { KlineBarDto, MarketQuoteDto } from '../models/market.models';
import { OrderDto, TradeDto, uniqueClosedTrips } from '../models/ledger';
import { hasBotId, isExternalPosition, PositionDto } from '../models/positions';
import { RiskPreviewDto, RiskProfileDto, SaveRiskProfileRequest } from '../models/risk.models';
import {
  BacktestResultDto,
  FundingTakeDesk,
  NewsActivityItem,
  NewsDeskDto,
  NewsOrderItem,
  NewsStatsDto,
  PriceActionOccurrenceDto,
  PriceActionResearchSummaryDto,
  RunBacktestRequest,
  ScalpingCoverageDto,
  ScalpingResearchRunDto,
  ScalpingResearchSummaryDto,
  UnexplainedPumpDesk,
} from '../models/research.models';
import {
  PriceActionArmDto,
  SaveStrategyRequest,
  SetPriceActionArmRequest,
  StrategyDto,
  StrategyPreviewDto,
  CrossSectionalReversalStatusDto,
} from '../models/strategy.models';
import {
  BotDto,
  CreateBotsResult,
  DeleteBotsResult,
  ExchangeConnectionDto,
  FlattenAllReport,
  PerformanceDto,
  PortfolioDto,
  SetBotsActiveResult,
  StartBotsResult,
  StopBotsResult,
  SystemHealthDto,
} from '../models/trading.models';

@Injectable({ providedIn: 'root' })
export class TradingService {
  private readonly overviewApi = inject(OverviewApi);
  private readonly botsApi = inject(BotsApi);
  private readonly strategiesApi = inject(StrategiesApi);
  private readonly riskApi = inject(RiskApi);
  private readonly ledgerApi = inject(LedgerApi);
  private readonly exchangeApi = inject(ExchangeApi);
  private readonly researchApi = inject(ResearchApi);
  private readonly backtestApi = inject(BacktestApi);
  private readonly ui = inject(UiStateService);
  readonly overview = signal<PortfolioDto | null>(null);
  readonly markets = signal<MarketQuoteDto[]>([]);
  readonly klines = signal<KlineBarDto[]>([]);
  readonly risk = signal<RiskProfileDto | null>(null);
  readonly strategies = signal<StrategyDto[]>([]);
  readonly riskProfiles = signal<RiskProfileDto[]>([]);
  readonly health = signal<SystemHealthDto | null>(null);
  readonly exchange = signal<ExchangeConnectionDto | null>(null);
  readonly loading = signal(false);
  readonly chartLoading = signal(false);
  readonly error = signal<string | null>(null);
  /** Null until the first overview answer. A failed quiet poll sets it to false without raising the page alert. */
  readonly restOk = signal<boolean | null>(null);
  /** A desk was started or stopped somewhere in the app. */
  readonly desksChanged = new Subject<void>();
  readonly restLatencyMs = signal<number | null>(null);
  readonly lastRestAt = signal<Date | null>(null);
  readonly performance = signal<PerformanceDto | null>(null);
  private overviewRequest: Promise<void> | null = null;
  private overviewPoll: ReturnType<typeof setInterval> | null = null;
  private healthPoll: ReturnType<typeof setInterval> | null = null;
  private klinesRequest = 0;
  private klinesSymbol = '';
  private hubConnected: (() => boolean) | null = null;
  private lastPerfAt = 0;

  readonly tickers = computed(() => this.overview()?.tickers ?? []);
  readonly bots = computed(() => this.overview()?.bots ?? []);
  readonly positions = computed(() => this.overview()?.positions ?? []);
  readonly ledgerOrders = signal<OrderDto[] | null>(null);
  readonly ledgerTrades = signal<TradeDto[] | null>(null);
  readonly trades = computed(() => this.ledgerTrades() ?? this.overview()?.trades ?? []);
  readonly orders = computed(() => this.ledgerOrders() ?? this.overview()?.orders ?? []);
  readonly signals = computed(() => this.overview()?.signals ?? []);
  readonly workspace = computed<WorkspaceMode>(() => this.ui.workspace());
  readonly workspaceBots = computed(() => {
    const live = this.ui.isLive();
    return this.bots().filter((bot) => (bot.mode === 'Live') === live);
  });
  readonly workspaceBotIds = computed(() => new Set(this.workspaceBots().map((bot) => bot.id)));
  readonly runningWorkspaceBots = computed(() =>
    this.workspaceBots().filter((bot) => bot.status === 'Running'),
  );
  readonly idleWorkspaceBots = computed(() =>
    this.workspaceBots().filter((bot) => bot.status !== 'Running'),
  );
  readonly workspacePositions = computed(() => {
    const ids = this.workspaceBotIds();
    const live = this.ui.isLive();
    const books = this.workspacePositionBooks();
    // Live rows are real Binance exposure, so a row whose bot is not in the list is still shown.
    const rows = this.positions().filter((row) => (row.quantity ?? 0) > 0 && (live || ids.has(row.botId)));
    if (!live) {
      return [...rows].sort((a, b) => byTimeDesc(a.openedAt, b.openedAt));
    }
    const byCoin = new Map<string, PositionDto>();
    const preferOwner = (a: PositionDto, b: PositionDto): PositionDto => {
      const aOutside = isExternalPosition(a) || !hasBotId(a.botId) ? 0 : 1;
      const bOutside = isExternalPosition(b) || !hasBotId(b.botId) ? 0 : 1;
      if (aOutside !== bOutside) {
        return aOutside < bOutside ? a : b;
      }
      return byTimeDesc(a.openedAt, b.openedAt) >= 0 ? a : b;
    };
    for (const row of rows) {
      const key = row.symbol.trim().toUpperCase();
      const existing = byCoin.get(key);
      if (!existing) {
        byCoin.set(key, row);
        continue;
      }
      const filled = row.source === 'Binance' ? row : existing.source === 'Binance' ? existing : row;
      const snapshot = preferOwner(existing, row);
      const entry = filled.averageEntryPrice || snapshot.averageEntryPrice;
      byCoin.set(key, {
        ...snapshot,
        quantity: filled.quantity,
        averageEntryPrice: entry,
        currentPrice: filled.currentPrice || snapshot.currentPrice,
        unrealizedPnL: filled.unrealizedPnL,
        notionalUsdt: filled.quantity * entry,
      });
    }
    for (const [key, row] of byCoin) {
      if (ids.has(row.botId) || isExternalPosition(row)) {
        continue;
      }
      const owned = books
        .filter((book) => book.symbol.trim().toUpperCase() === key)
        .sort((a, b) => Date.parse(a.openedAt) - Date.parse(b.openedAt));
      const owner = owned[0];
      if (!owner) {
        continue;
      }
      byCoin.set(key, {
        ...owner,
        currentPrice: row.currentPrice || owner.currentPrice,
        unrealizedPnL: row.unrealizedPnL,
        quantity: row.quantity || owner.quantity,
      });
    }
    return [...byCoin.values()].sort((a, b) => byTimeDesc(a.openedAt, b.openedAt));
  });
  readonly workspacePositionBooks = computed(() => {
    const ids = this.workspaceBotIds();
    const books = this.overview()?.positionBooks;
    const source = books && books.length > 0 ? books : this.positions();
    return source.filter((row) => (row.quantity ?? 0) > 0 && ids.has(row.botId));
  });
  readonly workspaceTrades = computed(() => {
    const ids = this.workspaceBotIds();
    const live = this.ui.isLive();
    const snap = this.performance();
    const extra =
      snap && snap.mode === this.ui.workspace()
        ? snap.recentTrades.filter((row) => !this.trades().some((existing) => existing.id === row.id))
        : [];
    const merged = extra.length ? [...this.trades(), ...extra] : this.trades();
    return uniqueClosedTrips(
      merged.filter((row) => {
        if (row.mode) {
          return (row.mode === 'Live') === live;
        }
        return ids.has(row.botId);
      }),
    ).sort((a, b) => byTimeDesc(a.closedAt ?? a.openedAt, b.closedAt ?? b.openedAt));
  });
  readonly workspaceOrders = computed(() => {
    const ids = this.workspaceBotIds();
    const live = this.ui.isLive();
    return this.orders()
      .filter((row) => {
        if (row.mode) {
          return (row.mode === 'Live') === live;
        }
        return ids.has(row.botId) || (live && row.source === 'Binance');
      })
      .sort((a, b) => byTimeDesc(a.createdAt, b.createdAt));
  });
  readonly workspaceSignals = computed(() => {
    const ids = this.workspaceBotIds();
    return this.signals()
      .filter((row) => ids.has(row.botId))
      .sort((a, b) => byTimeDesc(a.timestamp, b.timestamp));
  });

  belongsToWorkspace(bot: BotDto): boolean {
    return (bot.mode === 'Live') === this.ui.isLive();
  }

  workspaceMismatchMessage(bot: BotDto): string {
    return `This bot is stored as ${bot.mode}. Only live bots can be started.`;
  }

  startWorkspaceSymbol(symbol: string, strategyId?: string, riskProfileId?: string): Promise<BotDto> {
    return this.startSymbol(symbol, this.ui.workspace(), strategyId, riskProfileId);
  }

  createWorkspaceBots(strategyId: string, riskProfileId: string, symbols: string[]): Promise<CreateBotsResult> {
    return this.botsApi.create(this.ui.workspace(), strategyId, riskProfileId, symbols);
  }

  startWorkspaceBot(bot: BotDto): Promise<BotDto> {
    if (!this.belongsToWorkspace(bot)) {
      return Promise.reject(new Error(this.workspaceMismatchMessage(bot)));
    }
    return this.startBot(bot.id);
  }

  stopWorkspaceBot(bot: BotDto): Promise<BotDto> {
    if (!this.belongsToWorkspace(bot)) {
      return Promise.reject(new Error(this.workspaceMismatchMessage(bot)));
    }
    return this.stopBot(bot.id);
  }

  deleteWorkspaceBots(bots: BotDto[]): Promise<DeleteBotsResult> {
    const ids = bots.filter((bot) => this.belongsToWorkspace(bot)).map((bot) => bot.id);
    if (!ids.length) {
      return Promise.reject(new Error('Switch the header to this bot’s workspace first.'));
    }
    return this.botsApi.delete(this.ui.workspace(), ids);
  }

  deleteWorkspaceBot(bot: BotDto): Promise<DeleteBotsResult> {
    return this.deleteWorkspaceBots([bot]);
  }

  stopWorkspaceAll(): Promise<StopBotsResult> {
    return this.botsApi.stopAll(this.ui.workspace());
  }

  startWorkspaceAll(): Promise<StartBotsResult> {
    return this.botsApi.startAll(this.ui.workspace());
  }

  stopWorkspaceStrategy(strategyId: string): Promise<StopBotsResult> {
    return this.botsApi.stopStrategy(this.ui.workspace(), strategyId);
  }

  setWorkspaceStrategyNotActive(strategyId: string, isNotActive: boolean): Promise<SetBotsActiveResult> {
    return this.botsApi.setStrategyNotActive(this.ui.workspace(), strategyId, isNotActive);
  }

  startWorkspaceStrategy(strategyId: string): Promise<StartBotsResult> {
    return this.botsApi.startStrategy(this.ui.workspace(), strategyId);
  }

  async refresh(quiet = false): Promise<void> {
    if (this.overviewRequest && quiet) {
      return;
    }
    // A poll sent before an action can answer with the state from before it, so ask again after it lands.
    while (this.overviewRequest) {
      await this.overviewRequest;
    }
    const request = this.fetchOverview(quiet).finally(() => (this.overviewRequest = null));
    this.overviewRequest = request;
    await request;
  }

  private async fetchOverview(quiet: boolean): Promise<void> {
    if (!quiet) {
      this.loading.set(true);
    }
    const started = performance.now();
    try {
      const overview = await this.overviewApi.getOverview();
      this.overview.set({ ...overview, tickers: overview.tickers ?? [] });
      this.error.set(null);
      this.restOk.set(true);
      this.restLatencyMs.set(Math.round(performance.now() - started));
      this.lastRestAt.set(new Date());
      if (!quiet || !this.performance() || Date.now() - this.lastPerfAt > 60_000) {
        this.lastPerfAt = Date.now();
        void this.refreshPerformance();
      }
    } catch {
      this.restOk.set(false);
      if (!quiet) {
        this.error.set('Binance connection lost. Market data is temporarily unavailable.');
      }
    } finally {
      if (!quiet) {
        this.loading.set(false);
      }
    }
  }

  startOverviewPoll(isHubConnected?: () => boolean, periodMs = 12_000): void {
    this.stopOverviewPoll();
    this.hubConnected = isHubConnected ?? null;
    this.overviewPoll = setInterval(() => {
      if (this.hubConnected?.()) {
        const last = this.lastRestAt()?.getTime() ?? 0;
        if (Date.now() - last < 55_000) {
          return;
        }
      }
      void this.refresh(true);
    }, periodMs);
    this.healthPoll = setInterval(() => void this.refreshHealth(), 30_000);
  }

  stopOverviewPoll(): void {
    if (this.overviewPoll !== null) {
      clearInterval(this.overviewPoll);
      this.overviewPoll = null;
    }
    if (this.healthPoll !== null) {
      clearInterval(this.healthPoll);
      this.healthPoll = null;
    }
  }

  async refreshMarkets(): Promise<void> {
    try {
      const markets = await this.overviewApi.getMarkets();
      this.markets.set(markets ?? []);
    } catch {
      this.markets.set([]);
    }
  }

  async refreshHealth(): Promise<void> {
    try {
      this.health.set(await this.overviewApi.getHealth());
    } catch {
      this.health.set(null);
    }
  }

  async refreshRisk(): Promise<void> {
    try {
      this.risk.set(await this.riskApi.getProfile());
    } catch {
      this.risk.set(null);
    }
  }

  crossSectionalReversal(): Promise<CrossSectionalReversalStatusDto> {
    return this.strategiesApi.crossSectionalReversal();
  }

  async refreshCatalog(): Promise<void> {
    try {
      const [strategies, profiles] = await Promise.all([
        this.strategiesApi.list(),
        this.riskApi.listProfiles(),
      ]);
      this.strategies.set(strategies ?? []);
      this.riskProfiles.set(profiles ?? []);
      const active = (profiles ?? []).find((row) => row.isActive) ?? profiles?.[0] ?? this.risk();
      if (active) {
        this.risk.set(active);
      }
      this.syncWorkspacePrefs(strategies ?? [], profiles ?? []);
    } catch {
      // Keep the last known catalog. One failed request must not empty it for every page.
    }
  }

  createStrategy(body: SaveStrategyRequest): Promise<StrategyDto> {
    return this.strategiesApi.create(body);
  }

  updateStrategy(id: string, body: SaveStrategyRequest): Promise<StrategyDto> {
    return this.strategiesApi.update(id, body);
  }

  priceActionArm(): Promise<PriceActionArmDto> {
    return this.strategiesApi.priceActionArm();
  }

  setPriceActionArm(body: SetPriceActionArmRequest): Promise<PriceActionArmDto> {
    return this.strategiesApi.setPriceActionArm(body);
  }

  setStrategyEnabled(id: string, enabled: boolean): Promise<StrategyDto> {
    return this.strategiesApi.setEnabled(id, enabled);
  }

  previewStrategy(id: string, symbol: string, limit = 80): Promise<StrategyPreviewDto> {
    return this.strategiesApi.preview(id, symbol, limit);
  }

  createRiskProfile(body: SaveRiskProfileRequest): Promise<RiskProfileDto> {
    return this.riskApi.create(body);
  }

  updateRiskProfile(id: string, body: SaveRiskProfileRequest): Promise<RiskProfileDto> {
    return this.riskApi.update(id, body);
  }

  activateRiskProfile(id: string): Promise<RiskProfileDto> {
    return this.riskApi.activate(id);
  }

  fetchRiskPreview(mode: WorkspaceMode, price: number): Promise<RiskPreviewDto> {
    return this.riskApi.preview(mode, price);
  }

  async loadKlines(symbol: string, interval: string): Promise<void> {
    const request = ++this.klinesRequest;
    if (symbol !== this.klinesSymbol) {
      this.klinesSymbol = symbol;
      this.klines.set([]);
    }
    this.chartLoading.set(true);
    try {
      const bars = await this.overviewApi.getKlines(symbol, interval);
      if (request === this.klinesRequest) {
        this.klines.set(bars ?? []);
      }
    } catch {
      if (request === this.klinesRequest) {
        this.klines.set([]);
      }
    } finally {
      if (request === this.klinesRequest) {
        this.chartLoading.set(false);
      }
    }
  }

  applyOverview(overview: PortfolioDto): void {
    this.overview.set({ ...overview, tickers: overview.tickers ?? [] });
  }

  applyTicker(symbol: string, price: number, timestamp: string): void {
    const current = this.overview();
    if (current) {
      const tickers = [...(current.tickers ?? [])];
      const existing = tickers.find((item) => item.symbol === symbol);
      const next = {
        symbol,
        displayName: existing?.displayName ?? symbol,
        marketCapRank: existing?.marketCapRank ?? 999,
        price,
        timestamp,
      };
      const index = tickers.findIndex((item) => item.symbol === symbol);
      if (index >= 0) {
        tickers[index] = next;
      } else {
        tickers.push(next);
      }
      tickers.sort((a, b) => a.marketCapRank - b.marketCapRank);
      const positions = (current.positions ?? []).map((row) => {
        if (row.quantity <= 0 || row.symbol.trim().toUpperCase() !== symbol.trim().toUpperCase()) {
          return row;
        }
        const long = row.side === 'Long' || row.side === 'Buy' || row.side === 'BUY';
        const unrealized = (long ? price - row.averageEntryPrice : row.averageEntryPrice - price) * row.quantity;
        return { ...row, currentPrice: price, unrealizedPnL: unrealized };
      });
      const unrealizedTotal = uniqueUnrealized(positions);
      this.overview.set({
        ...current,
        ticker: symbol === current.ticker?.symbol ? next : (current.ticker ?? next),
        tickers,
        positions,
        unrealizedPnL: current.unrealizedPnL,
        liveUnrealizedPnL: unrealizedTotal,
        health: 'Healthy',
      });
    }
    this.markets.update((rows) =>
      rows.map((row) => (row.symbol === symbol ? { ...row, price, timestamp } : row)),
    );
  }

  startSymbol(symbol: string, mode: 'Live', strategyId?: string, riskProfileId?: string): Promise<BotDto> {
    return this.botsApi.startSymbol(symbol, mode, strategyId, riskProfileId);
  }

  async exchangeStatus(): Promise<ExchangeConnectionDto> {
    const status = await this.exchangeApi.status();
    this.exchange.set(status);
    return status;
  }

  async saveExchangeKeys(apiKey: string, apiSecret: string): Promise<ExchangeConnectionDto> {
    const status = await this.exchangeApi.saveCredentials(apiKey, apiSecret);
    this.exchange.set(status);
    return status;
  }

  startBot(botId: string): Promise<BotDto> {
    return this.botsApi.start(botId);
  }

  stopBot(botId: string): Promise<BotDto> {
    return this.botsApi.stop(botId);
  }

  flattenAll(): Promise<FlattenAllReport> {
    return this.deskAction(this.botsApi.flattenAll());
  }

  emergencyStop(): Promise<void> {
    return this.deskAction(this.botsApi.emergencyStop());
  }

  private deskAction<T>(action: Promise<T>): Promise<T> {
    return action.finally(() => this.desksChanged.next());
  }

  listBots(): Promise<BotDto[]> {
    return this.botsApi.list();
  }

  listOrders(): Promise<OrderDto[]> {
    return this.ledgerApi.listOrders();
  }

  async loadLedgerBook(): Promise<void> {
    try {
      const [orders, trades] = await Promise.all([this.listOrders(), this.listTrades()]);
      this.ledgerOrders.set(orders ?? []);
      this.ledgerTrades.set(trades ?? []);
    } catch {
      /* keep the last full ledger, or overview until the next visit */
    }
  }

  listPositions(): Promise<PositionDto[]> {
    return this.ledgerApi.listPositions();
  }

  closePosition(positionId: string): Promise<void> {
    return this.ledgerApi.closePosition(positionId);
  }

  listTrades(): Promise<TradeDto[]> {
    return this.ledgerApi.listTrades();
  }

  runBacktest(body: RunBacktestRequest): Promise<BacktestResultDto> {
    return this.backtestApi.run(body);
  }

  async refreshPerformance(mode: WorkspaceMode = this.ui.workspace()): Promise<void> {
    try {
      const row = await this.overviewApi.getPerformance(mode);
      if (this.ui.workspace() === mode) {
        this.performance.set(row);
      }
    } catch {
      /* keep the last known results; null stays null until the first answer */
    }
  }

  scalpingResearch(): Promise<ScalpingResearchSummaryDto> {
    return this.researchApi.scalping();
  }

  newsDesk(): Promise<NewsDeskDto> {
    return this.researchApi.newsDesk();
  }

  newsOrders(): Promise<NewsOrderItem[]> {
    return this.researchApi.newsOrders();
  }

  newsStats(days: number): Promise<NewsStatsDto> {
    return this.researchApi.newsStats(days);
  }

  newsActivity(take: number): Promise<NewsActivityItem[]> {
    return this.researchApi.newsActivity(take);
  }

  pumpShorts(): Promise<UnexplainedPumpDesk> {
    return this.researchApi.pumpShorts();
  }

  fundingTake(): Promise<FundingTakeDesk> {
    return this.researchApi.fundingTake();
  }

  startNewsTrading(): Promise<unknown> {
    return this.deskAction(this.researchApi.startNewsTrading());
  }

  stopNewsTrading(): Promise<unknown> {
    return this.deskAction(this.researchApi.stopNewsTrading());
  }

  startPumpShorts(): Promise<unknown> {
    return this.deskAction(this.researchApi.startPumpShorts());
  }

  stopPumpShorts(): Promise<unknown> {
    return this.deskAction(this.researchApi.stopPumpShorts());
  }

  startFundingTake(): Promise<unknown> {
    return this.deskAction(this.researchApi.startFundingTake());
  }

  stopFundingTake(): Promise<unknown> {
    return this.deskAction(this.researchApi.stopFundingTake());
  }

  scalpingCoverage(): Promise<ScalpingCoverageDto[]> {
    return this.researchApi.scalpingCoverage();
  }

  scalpingRun(id: string): Promise<ScalpingResearchRunDto> {
    return this.researchApi.scalpingRun(id);
  }

  priceActionResearch(): Promise<PriceActionResearchSummaryDto> {
    return this.researchApi.priceAction();
  }

  priceActionOccurrences(): Promise<PriceActionOccurrenceDto[]> {
    return this.researchApi.priceActionOccurrences();
  }

  private syncWorkspacePrefs(strategies: StrategyDto[], profiles: RiskProfileDto[]): void {
    if (!strategies.some((row) => row.id === this.ui.preferredStrategyId())) {
      this.ui.setPreferredStrategyId(strategies.find((row) => row.isEnabled)?.id ?? strategies[0]?.id ?? '');
    }
    if (!profiles.some((row) => row.id === this.ui.preferredRiskId())) {
      this.ui.setPreferredRiskId(profiles.find((row) => row.isActive)?.id ?? profiles[0]?.id ?? '');
    }
  }
}

function uniqueUnrealized(positions: PositionDto[]): number {
  const taken = new Set<string>();
  let sum = 0;
  for (const row of positions) {
    if (row.quantity <= 0) {
      continue;
    }
    const key = row.symbol.trim().toUpperCase();
    if (taken.has(key)) {
      continue;
    }
    taken.add(key);
    sum += row.unrealizedPnL;
  }
  return sum;
}
