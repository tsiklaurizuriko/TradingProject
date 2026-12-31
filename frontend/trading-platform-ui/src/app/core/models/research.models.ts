import { KnownSum, knownSum } from './format';

export interface RunBacktestRequest {
  strategyId: string | null;
  symbol: string;
  timeframe: string;
  from: string;
  to: string;
  initialCapital: number;
  riskPercent: number;
  leverage: number;
  feesPercent: number;
  slippagePercent: number;
}

export interface BacktestTradeDto {
  openedAt: string;
  closedAt: string;
  quantity: number;
  entryPrice: number;
  exitPrice: number;
  pnL: number;
  fees: number;
  reason: string;
}

export interface BacktestResultDto {
  id: string;
  status: string;
  symbol: string;
  timeframe: string;
  strategyName: string;
  strategyVersion: number;
  from: string;
  to: string;
  initialBalance: number;
  finalBalance: number;
  netProfit: number;
  returnPercent: number;
  numberOfTrades: number;
  winRate: number;
  profitFactor: number;
  averageWin: number;
  averageLoss: number;
  maximumDrawdown: number;
  sharpeRatio: number | null;
  feesPaid: number;
  largestWinningTrade: number;
  largestLosingTrade: number;
  barsUsed: number;
  assumptions: string;
  equity: { time: number; equity: number }[];
  trades: BacktestTradeDto[];
}

export interface ScalpingCoverageDto {
  coin: string;
  timeframe: string;
  start: string | null;
  end: string | null;
  source: string;
  gaps: number;
  bars: number;
  takerCoverage: number;
  status: string;
  notes: string;
}

export interface ScalpingStrategyStatusDto {
  templateKey: string;
  name: string;
  family: string;
  status: string;
  blurb: string;
  operatorCatalog: boolean;
  enabled: boolean;
}

export interface ScalpingBookDto {
  candidateId: string;
  coin: string;
  timeframe: string;
  phase: string;
  costLabel: string;
  status: string;
  tradeCount: number;
  profitFactor: number | null;
  medianHoldingMinutes: number | null;
  p25HoldingMinutes: number | null;
  p75HoldingMinutes: number | null;
  netPnl: number;
}

export interface ScalpingRejectDto {
  time: string;
  strategyKey: string;
  coin: string;
  reason: string;
}

export interface NewsDeskRow {
  name: string;
  status: string;
}

export interface NewsFeedItem {
  publishedAt: string;
  publisher: string;
  providers: string;
  title: string;
  url: string;
  coin: string | null;
  classification: string | null;
  impact: number | null;
  confidence: number | null;
  evaluated: boolean;
  detail: string;
}

export interface NewsProviderHealthItem {
  provider: string;
  enabled: boolean;
  status: string;
  lastAttemptUtc: string | null;
  lastSuccessUtc: string | null;
  lastError: string | null;
  lastErrorUtc: string | null;
  nextEligibleUtc: string | null;
  fetched: number;
  inserted: number;
  deduplicated: number;
  rejected: number;
}

export interface NewsActivityItem {
  at: string;
  coin: string;
  headline: string;
  url: string | null;
  source: string;
  verdict: string;
  orderState: string;
  why: string;
  orderLine: string | null;
  confidence: number | null;
  impact: number | null;
  alreadyPricedIn: number | null;
  reason?: string | null;
}

export interface NewsOrderItem {
  coin: string;
  side: string;
  headline: string;
  url: string | null;
  status: string;
  exchangeOrderId: string | null;
  entry: number;
  quantity: number;
  stopLoss: number;
  takeProfit: number;
  fees: number;
  requestedAt: string;
  filledAt: string | null;
  closedAt: string | null;
  exitReason: string | null;
  realizedPnl: number | null;
  unrealizedPnl: number | null;
  horizonMinutes: number;
  newsToFillMs: number | null;
  riskReason: string | null;
}

export interface NewsReasonCount {
  reason: string;
  count: number;
}

export interface NewsStatsDto {
  since: string;
  articles: number;
  analyzed: number;
  analyzedOk: number;
  decisions: number;
  signals: number;
  orders: number;
  openPositions: number;
  wins: number;
  losses: number;
  realizedPnl: number;
  rejections: NewsReasonCount[];
}

export interface NewsDeskDto {
  enabled: boolean;
  running: boolean;
  mode: string;
  universeCount: number;
  articles: number;
  events: number;
  latestNews: string | null;
  signal: string | null;
  newsScore: number | null;
  marketScore: number | null;
  finalScore: number | null;
  risk: string | null;
  order: string | null;
  entry: number | null;
  quantity: number | null;
  stopLoss: number | null;
  takeProfit: number | null;
  reason: string | null;
  collectionStatus?: string | null;
  items?: NewsFeedItem[];
  activity?: NewsActivityItem[];
  providers?: NewsProviderHealthItem[];
}

export interface UnexplainedPumpPosition {
  coin: string;
  side: string;
  entry: number;
  pumpHigh: number;
  mark: number | null;
  openedAt: string;
  open: boolean;
  closeReason: string | null;
  quantity: number;
  pnl: number | null;
  pnlKnown: boolean;
}

export interface UnexplainedPumpCheck {
  at: string;
  coin: string;
  signal: string;
  orderState: string;
  reason: string;
  rise: number;
  daySpan: number;
  pumpHigh: number;
  entry: number;
  quantity: number | null;
  stop: number | null;
  takeProfit: number | null;
  validUntil?: string | null;
}

/** Hours and minutes until the rolling 24-hour rise falls under the pump line. */
export function pumpTimeLeft(validUntil: string | null | undefined, now = Date.now()): string {
  if (!validUntil) {
    return '—';
  }
  const end = Date.parse(validUntil);
  if (!Number.isFinite(end)) {
    return '—';
  }
  const left = end - now;
  if (left <= 0) {
    return '0m';
  }
  const minutes = Math.max(1, Math.floor(left / 60000));
  const hours = Math.floor(minutes / 60);
  const mins = minutes % 60;
  if (hours <= 0) {
    return `${mins}m`;
  }
  return mins === 0 ? `${hours}h 0m` : `${hours}h ${mins}m`;
}

export function pumpOpenPositions(rows: UnexplainedPumpPosition[]): UnexplainedPumpPosition[] {
  return rows.filter((row) => row.open);
}

export function pumpClosedPositions(rows: UnexplainedPumpPosition[]): UnexplainedPumpPosition[] {
  return rows.filter((row) => !row.open);
}

/** Coins the latest scan is still watching. An older check is a setup that already ended. */
export function pumpWaitingChecks(
  positions: UnexplainedPumpPosition[],
  checks: UnexplainedPumpCheck[],
  lastScanUtc?: string | null,
): UnexplainedPumpCheck[] {
  const scan = Date.parse(lastScanUtc ?? '');
  const freshAfter = Number.isFinite(scan) ? scan - 15 * 60 * 1000 : Date.now() - 15 * 60 * 1000;
  const open = new Set(
    positions.filter((row) => row.open).map((row) => row.coin.trim().toUpperCase()),
  );
  const seen = new Set<string>();
  const waiting: UnexplainedPumpCheck[] = [];
  const ordered = [...checks].sort((a, b) => Date.parse(b.at) - Date.parse(a.at));
  for (const row of ordered) {
    const coin = row.coin.trim().toUpperCase();
    if (!coin || open.has(coin) || seen.has(coin) || row.orderState === 'Filled') {
      continue;
    }
    seen.add(coin);
    if (Date.parse(row.at) < freshAfter) {
      continue;
    }
    waiting.push(row);
  }
  return waiting;
}

export interface UnexplainedPumpDesk {
  enabled: boolean;
  lastScanUtc: string | null;
  positions: UnexplainedPumpPosition[];
  decisions: UnexplainedPumpCheck[];
}

export interface FundingTakePosition {
  coin: string;
  side: string;
  entry: number;
  mark: number | null;
  fundingRate: number;
  fundingAt: string;
  openedAt: string;
  open: boolean;
  closeReason: string | null;
  quantity: number;
  pnl: number | null;
  pnlKnown: boolean;
  stage?: string;
}

export interface FundingTakeCheck {
  at: string;
  coin: string;
  signal: string;
  orderState: string;
  reason: string;
  fundingRate: number;
  fundingAt: string | null;
  entry: number;
  quantity: number | null;
}

export interface FundingTakeDesk {
  enabled: boolean;
  lastScanUtc: string | null;
  positions: FundingTakePosition[];
  decisions: FundingTakeCheck[];
}

export function fundingOpenPositions(rows: FundingTakePosition[]): FundingTakePosition[] {
  return rows.filter((row) => row.open);
}

export function fundingClosedPositions(rows: FundingTakePosition[]): FundingTakePosition[] {
  return rows.filter((row) => !row.open);
}

export function fundingWaitingChecks(
  positions: FundingTakePosition[],
  checks: FundingTakeCheck[],
  lastScanUtc?: string | null,
): FundingTakeCheck[] {
  const scan = Date.parse(lastScanUtc ?? '');
  const freshAfter = Number.isFinite(scan) ? scan - 15 * 60 * 1000 : Date.now() - 15 * 60 * 1000;
  const open = new Set(positions.filter((row) => row.open).map((row) => row.coin.trim().toUpperCase()));
  const seen = new Set<string>();
  const waiting: FundingTakeCheck[] = [];
  const ordered = [...checks].sort((a, b) => Date.parse(b.at) - Date.parse(a.at));
  for (const row of ordered) {
    const coin = row.coin.trim().toUpperCase();
    if (!coin || open.has(coin) || seen.has(coin) || row.orderState === 'Filled') {
      continue;
    }
    seen.add(coin);
    if (Date.parse(row.at) < freshAfter) {
      continue;
    }
    waiting.push(row);
  }
  return waiting;
}

/** Card figures of one desk. Null means the desk has not been loaded yet, so nothing is known. */
export interface DeskFigures {
  open: number;
  waiting: number;
  closed: number;
  openPnl: KnownSum;
  result: KnownSum;
}

export function newsDeskFigures(orders: NewsOrderItem[] | null): DeskFigures | null {
  if (!orders) {
    return null;
  }
  const open = orders.filter((row) => row.filledAt && !row.closedAt);
  const closed = orders.filter((row) => row.filledAt && row.closedAt);
  const openPnl = open.map((row) => row.unrealizedPnl);
  return {
    open: open.length,
    waiting: 0,
    closed: closed.length,
    openPnl: knownSum(openPnl),
    result: knownSum([...openPnl, ...closed.map((row) => row.realizedPnl)]),
  };
}

export function pumpDeskFigures(desk: UnexplainedPumpDesk | null): DeskFigures | null {
  return desk && scanDeskFigures(desk.positions, pumpWaitingChecks(desk.positions, desk.decisions, desk.lastScanUtc).length);
}

export function fundingDeskFigures(desk: FundingTakeDesk | null): DeskFigures | null {
  return desk && scanDeskFigures(desk.positions, fundingWaitingChecks(desk.positions, desk.decisions, desk.lastScanUtc).length);
}

function scanDeskFigures(rows: { open: boolean; pnl: number | null; pnlKnown: boolean }[], waiting: number): DeskFigures {
  const open = rows.filter((row) => row.open);
  const pnl = (row: { pnl: number | null; pnlKnown: boolean }) => (row.pnlKnown ? row.pnl : null);
  return {
    open: open.length,
    waiting,
    closed: rows.length - open.length,
    openPnl: knownSum(open.map(pnl)),
    result: knownSum(rows.map(pnl)),
  };
}

export interface ScalpingResearchSummaryDto {
  confirmation: string;
  liveOff: boolean;
  scalpingLiveOff: boolean;
  isolatedEnforced: boolean;
  riskEngineAuthoritative: boolean;
  validatedForPaperAssigned: boolean;
  lastRunId: string | null;
  strategies: ScalpingStrategyStatusDto[];
  coverage: ScalpingCoverageDto[];
  books: ScalpingBookDto[];
  occupancyRejects: ScalpingRejectDto[];
  sameCoinRejects: number;
  slotRejects: number;
  heatRejects: number;
}

export interface ScalpingResearchRunDto {
  id: string;
  summary: ScalpingResearchSummaryDto;
}

export interface PriceActionSequenceDto {
  coin: string;
  timeframe: string;
  name: string;
  occurrences: number;
  meanFwd1: number;
  meanFwd3: number;
  meanFwd5: number;
  medianMfe: number;
  medianMae: number;
  hitPos50: number;
  hitNeg50: number;
}

export interface PriceActionPatternStatDto {
  coin: string;
  timeframe: string;
  patternType: string;
  status: string;
  occurrences: number;
  meanFwd3: number;
  medianMfe: number;
  medianMae: number;
}

export interface PriceActionPointDto {
  role: string;
  price: number;
  time: string | null;
}

export interface PriceActionBarDto {
  time: number;
  open: number;
  high: number;
  low: number;
  close: number;
  volume: number;
}

export interface PriceActionOccurrenceDto {
  coin: string;
  timeframe: string;
  patternType: string;
  version: string;
  start: string | null;
  detection: string | null;
  confirmation: string | null;
  entry: string | null;
  neckline: number | null;
  level: number | null;
  direction: string;
  status: string;
  points: PriceActionPointDto[];
  bars: PriceActionBarDto[];
}

export interface PriceActionDataCoverageDto {
  coin: string;
  timeframe: string;
  requestedFrom: string;
  requestedTo: string;
  actualFirstBar: string | null;
  actualLastBar: string | null;
  barCount: number;
  expectedBarCount: number;
  gapCount: number;
  missingBarCount: number;
  duplicateCount: number;
  coveragePercent: number;
  downloadedPages: number;
  cacheHits: number;
  cacheMisses: number;
  continuous: boolean;
  qualityPassed: boolean;
  status: string;
}

export interface PriceActionResearchSummaryDto {
  confirmation: string;
  liveOff: boolean;
  scalpingLiveOff: boolean;
  priceActionLiveOff: boolean;
  isolatedEnforced: boolean;
  riskEngineAuthoritative: boolean;
  validatedForPaperAssigned: boolean;
  cupAndHandle: string;
  lastRunId: string | null;
  strategies: ScalpingStrategyStatusDto[];
  coverage: ScalpingCoverageDto[];
  books: ScalpingBookDto[];
  sequences: PriceActionSequenceDto[];
  patterns: PriceActionPatternStatDto[];
  occurrences: PriceActionOccurrenceDto[];
  hypotheses: string[];
  dataExpansion: PriceActionDataCoverageDto[];
  occupancyRejects: ScalpingRejectDto[];
  sameCoinRejects: number;
  slotRejects: number;
  heatRejects: number;
}

export interface PatternOverlay {
  neckline?: number | null;
  detection?: string | null;
  confirmation?: string | null;
  entry?: string | null;
  points: PriceActionPointDto[];
}
