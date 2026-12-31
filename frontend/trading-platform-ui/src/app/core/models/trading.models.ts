import type { TickerDto } from './market.models';
import type { OrderDto, TradeDto } from './ledger';
import type { PositionDto } from './positions';

export interface ExchangeConnectionDto {
  hasKeys: boolean;
  liveReady: boolean;
  canTrade: boolean;
  apiKeyHint: string | null;
  usdtFree: number | null;
  message: string | null;
  spotUsdt?: number;
  fundingUsdt?: number;
  futuresUsdt?: number;
  totalEquity?: number;
}

export interface SystemHealthDto {
  status: string;
  liveTradingEnabled: boolean;
  supportedMode?: string;
  defaultMode: string;
  liveEntryGateOpen?: boolean;
  unresolvedOrderCount?: number;
  reconciliationReady?: boolean;
  databaseReady?: boolean;
  exchangeReady?: boolean;
  userStreamConnected?: boolean;
  userStreamMessage?: string | null;
  /** One venue per API process: Live, Shadow or Testnet. */
  venue?: 'Live' | 'Shadow' | 'Testnet' | string;
  entriesEnabled?: boolean;
  blockedReason?: string | null;
  entries: Record<string, { status: string; description?: string }>;
}

export interface BotDto {
  id: string;
  name: string;
  status: string;
  mode: string;
  symbol: string;
  displayName: string;
  marketCapRank: number;
  timeframe: string;
  strategyName: string;
  strategyVersion: number;
  riskProfileName: string;
  lastError: string | null;
  startedAt: string | null;
  strategyId?: string;
  riskProfileId?: string;
  createdAt?: string;
  isNotActive?: boolean;
}

export interface SetBotsActiveResult {
  updated: number;
  stopped: number;
}

export interface CreateBotsResult {
  created: number;
  skipped: number;
}

export interface StartBotsResult {
  started: number;
  failed: number;
  detail?: string | null;
}

export interface StopBotsResult {
  stopped: number;
  failed: number;
  detail?: string | null;
}

export interface FlattenAllReport {
  botsStopped: number;
  localPositionsClosed: number;
  exchangeClosesSent: number;
  remaining: string[];
  failures: string[];
  flat: boolean;
}

export interface DeleteBotsResult {
  deleted: number;
  skipped: number;
}

export interface PerformanceDayDto {
  date: string;
  pnL: number;
  cumulative: number;
}

export interface PerformanceSliceDto {
  name: string;
  closed: number;
  wins: number;
  realized: number;
  winRate: number;
  expectancy: number;
  bots: number;
}

export interface StrategyResultDto {
  name: string;
  entries: number;
  wins: number;
  losses: number;
  openEntries: number;
  realizedPnL: number;
  unrealizedPnL: number;
  stopLossPercent?: number | null;
  takeProfitPercent?: number | null;
  maxPositions?: number | null;
  externalBook?: boolean;
}

export interface PerformanceDto {
  mode: string;
  closedTrades: number;
  openTrades: number;
  openPositions: number;
  wins: number;
  losses: number;
  weekClosed: number;
  realizedPnL: number;
  unrealizedPnL: number;
  todaysPnL: number;
  feesPaid: number;
  winRate: number;
  expectancy: number;
  profitFactor: number;
  averageWin: number;
  averageLoss: number;
  best: number;
  worst: number;
  maxDrawdown: number;
  returnPercent: number;
  averageHoldHours: number | null;
  winStreak: number;
  lossStreak: number;
  days: PerformanceDayDto[];
  strategies: PerformanceSliceDto[];
  coins: PerformanceSliceDto[];
  recentTrades: TradeDto[];
  monthlyPnL?: number;
  strategyResults?: StrategyResultDto[] | null;
  feesStatus?: string;
  feeAsset?: string | null;
  grossPnL?: number;
  /** Null unless every closed trade's net is known. */
  netPnL?: number | null;
  knownNetPnL?: number;
  pendingNetTrades?: number;
  fundingPnL?: number;
  fundingMissingTrades?: number;
}

export function botBookResult(
  results: StrategyResultDto[] | null | undefined,
): { realized: number; unrealized: number; total: number; closed: number } | null {
  if (results == null) {
    return null;
  }
  const bots = results.filter((row) => !row.externalBook);
  const closed = bots.reduce((sum, row) => sum + Math.max(0, (row.entries ?? 0) - (row.openEntries ?? 0)), 0);
  const realized = bots.reduce((sum, row) => sum + (row.realizedPnL ?? 0), 0);
  const unrealized = bots.reduce((sum, row) => sum + (row.unrealizedPnL ?? 0), 0);
  return { realized, unrealized, total: realized + unrealized, closed };
}

export interface SignalDto {
  id: string;
  botId: string;
  symbol: string;
  signalType: string;
  price: number;
  reason: string;
  timestamp: string;
}

export interface PortfolioDto {
  portfolioValue: number;
  availableBalance: number;
  unrealizedPnL: number;
  realizedPnL: number;
  todaysPnL: number;
  liveTradingEnabled: boolean;
  health: string;
  ticker: TickerDto | null;
  tickers: TickerDto[];
  bots: BotDto[];
  positions: PositionDto[];
  orders: OrderDto[];
  trades: TradeDto[];
  signals: SignalDto[];
  liveHasKeys?: boolean;
  liveCanTrade?: boolean;
  liveEquity?: number;
  liveAvailable?: number;
  liveUnrealizedPnL?: number;
  liveTodaysPnL?: number;
  liveSpotUsdt?: number;
  liveFundingUsdt?: number;
  liveFuturesUsdt?: number;
  liveMessage?: string | null;
  positionBooks?: PositionDto[];
}
