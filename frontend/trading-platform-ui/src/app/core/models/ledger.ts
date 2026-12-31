import type { BotDto } from './trading.models';

export function uniqueClosedTrips(rows: TradeDto[]): TradeDto[] {
  const chosen: TradeDto[] = [];
  for (const row of rows) {
    if (!row.closedAt) {
      chosen.push(row);
      continue;
    }
    const index = chosen.findIndex((existing) => !!existing.closedAt && sameClosedTrip(existing, row));
    if (index < 0) {
      chosen.push(row);
      continue;
    }
    if (knownFee(row) > knownFee(chosen[index])) {
      chosen[index] = row;
    }
  }
  return chosen.filter((row) => !coveredQuantityShard(row, chosen));
}

function knownFee(row: TradeDto): number {
  return row.feeStatus === 'Known' ? (row.fees ?? 0) : -1;
}

function sameClosedTrip(left: TradeDto, right: TradeDto): boolean {
  if (left.symbol.trim().toUpperCase() !== right.symbol.trim().toUpperCase()) {
    return false;
  }
  const scale = Math.max(1e-8, Math.abs(left.quantity) * 0.0001);
  if (Math.abs(left.quantity - right.quantity) > scale) {
    return false;
  }
  const leftOpen = Date.parse(left.openedAt);
  const rightOpen = Date.parse(right.openedAt);
  const leftClose = Date.parse(left.closedAt ?? '');
  const rightClose = Date.parse(right.closedAt ?? '');
  if (!Number.isFinite(leftClose) || !Number.isFinite(rightClose) || !Number.isFinite(leftOpen) || !Number.isFinite(rightOpen)) {
    return false;
  }
  if (Math.abs(leftOpen - rightOpen) > 15 * 60 * 1000) {
    return false;
  }
  return leftOpen <= rightClose && rightOpen <= leftClose;
}

function coveredQuantityShard(row: TradeDto, rows: TradeDto[]): boolean {
  if (!row.closedAt || Math.abs(row.quantity) > 0) {
    return false;
  }
  const closed = Date.parse(row.closedAt);
  const coin = row.symbol.trim().toUpperCase();
  return rows.some((other) => {
    if (other === row || !other.closedAt || Math.abs(other.quantity) <= 0) {
      return false;
    }
    return other.symbol.trim().toUpperCase() === coin && Math.abs(Date.parse(other.closedAt) - closed) <= 2 * 60 * 1000;
  });
}

export interface OrderDto {
  id: string;
  clientOrderId: string;
  botId: string;
  symbol: string;
  side: string;
  type: string;
  price: number | null;
  quantity: number;
  filledQuantity: number;
  status: string;
  createdAt: string;
  exchangeOrderId: string | null;
  source?: string;
  pnL?: number | null;
  fee?: number | null;
  mode?: string;
  kind?: string;
  feeStatus?: string;
  feeAsset?: string | null;
}

export function isProtectionOrder(row: OrderDto): boolean {
  const kind = (row.kind || '').toLowerCase();
  if (kind === 'stop' || kind === 'takeprofit') {
    return true;
  }
  const type = (row.type || '').replace(/[_-\s]/g, '').toUpperCase();
  return type.includes('STOP') || type.includes('TAKEPROFIT');
}

export function orderKindLabel(row: OrderDto): string {
  if (!isProtectionOrder(row)) {
    return 'Market';
  }
  const kind = (row.kind || row.type || '').toLowerCase();
  return kind.includes('take') ? 'Take Profit Market' : 'Stop Market';
}

export function orderStatusLabel(row: OrderDto): string {
  const status = (row.status || '').toUpperCase();
  if (isProtectionOrder(row) && (status === 'SUBMITTED' || status === 'NEW' || status === 'WORKING')) {
    return 'Waiting';
  }
  if (status === 'FILLED' || status.includes('PARTIAL')) {
    return status.includes('PARTIAL') ? 'Partial' : 'Filled';
  }
  if (status === 'CANCELLED' || status === 'CANCELED') {
    return 'Cancelled';
  }
  if (status === 'REJECTED' || status === 'FAILED') {
    return 'Failed';
  }
  return row.status;
}

export function isWorkingOrder(row: OrderDto): boolean {
  const status = (row.status || '').toUpperCase();
  const label = orderStatusLabel(row).toUpperCase();
  if (label === 'WAITING') {
    return true;
  }
  return status === 'SUBMITTED' || status === 'NEW' || status === 'WORKING' || status === 'OPEN' || status === 'PENDING';
}

export function isFillOrder(row: OrderDto): boolean {
  if (isProtectionOrder(row) || isWorkingOrder(row)) {
    return false;
  }
  const client = (row.clientOrderId || '').toUpperCase();
  if (client.startsWith('BNT')) {
    return true;
  }
  const status = (row.status || '').toUpperCase();
  return status.includes('FILL');
}

export function isHistoryOrder(row: OrderDto): boolean {
  return !isWorkingOrder(row) && !(row.clientOrderId || '').toUpperCase().startsWith('BNT');
}

export function tradeHistoryFills(rows: OrderDto[]): OrderDto[] {
  const tagged = rows.filter((row) => (row.clientOrderId || '').toUpperCase().startsWith('BNT'));
  return tagged.length ? tagged : rows.filter(isFillOrder);
}

export interface TradeDto {
  id: string;
  botId: string;
  symbol: string;
  quantity: number;
  entryPrice: number;
  exitPrice: number | null;
  pnL: number;
  pnLPercent: number;
  fees: number | null;
  openedAt: string;
  closedAt: string | null;
  mode?: string;
  side?: string;
  feeStatus?: string;
  feeAsset?: string | null;
  /** Gross minus certified USDT fees plus funding. Null while fees are pending. */
  netPnL?: number | null;
  fundingPnL?: number | null;
  netPendingReason?: string | null;
  strategyName?: string | null;
}

export function tradeStrategyName(row: TradeDto, bots: readonly BotDto[]): string {
  const direct = (row.strategyName || '').trim();
  if (direct) {
    return direct;
  }
  const bot = bots.find((item) => item.id === row.botId);
  return (bot?.strategyName || '').trim();
}

export function dailyPnlSeries(
  trades: TradeDto[],
  days = 7,
  extraToday = 0,
): { date: string; pnl: number; cumulative: number; balance: number }[] {
  const start = new Date();
  start.setUTCHours(0, 0, 0, 0);
  start.setUTCDate(start.getUTCDate() - (days - 1));
  const buckets = new Map<string, number>();
  for (let i = 0; i < days; i += 1) {
    const day = new Date(start);
    day.setUTCDate(start.getUTCDate() + i);
    buckets.set(day.toISOString().slice(0, 10), 0);
  }
  for (const trade of trades) {
    if (!trade.closedAt) {
      continue;
    }
    const key = new Date(trade.closedAt).toISOString().slice(0, 10);
    if (buckets.has(key)) {
      buckets.set(key, (buckets.get(key) ?? 0) + trade.pnL);
    }
  }
  const today = new Date().toISOString().slice(0, 10);
  if (extraToday && buckets.has(today)) {
    buckets.set(today, (buckets.get(today) ?? 0) + extraToday);
  }
  let cumulative = 0;
  return [...buckets.entries()].map(([date, pnl]) => {
    cumulative += pnl;
    return { date, pnl, cumulative, balance: cumulative };
  });
}
