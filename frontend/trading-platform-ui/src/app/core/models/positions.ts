import type { BotDto } from './trading.models';
import type { StrategyDto } from './strategy.models';
import { deskDisplayName } from './desk-names';

export interface PositionDto {
  id: string;
  botId: string;
  symbol: string;
  side: string;
  quantity: number;
  averageEntryPrice: number;
  currentPrice: number;
  unrealizedPnL: number;
  realizedPnL: number;
  fees: number;
  openedAt: string;
  source?: string;
  initialRiskUsdt?: number;
  marginUsdt?: number;
  notionalUsdt?: number;
  leverage?: number;
  stopLossPercent?: number;
  takeProfitPercent?: number;
  stopLossPrice?: number;
  takeProfitPrice?: number;
  liquidationPrice?: number;
  riskPerTradePercent?: number;
}

/** Opened by a desk or by hand on Binance, not by a bot. */
export function isExternalPosition(row: PositionDto): boolean {
  return row.source === 'Pump Shorts' || row.source === 'News' || row.source === 'Funding Take' || row.source === 'Binance';
}

export function hasBotId(id: string | null | undefined): boolean {
  return !!id && id !== '00000000-0000-0000-0000-000000000000';
}

export function isolatedOwners(rows: PositionDto[]): PositionDto[] {
  const byCoin = new Map<string, PositionDto>();
  for (const row of rows) {
    if ((row.quantity ?? 0) <= 0 || !row.symbol) {
      continue;
    }
    const coin = row.symbol.trim().toUpperCase();
    const existing = byCoin.get(coin);
    if (!existing || isolatedOwnerRank(row) < isolatedOwnerRank(existing)) {
      byCoin.set(coin, row);
    }
  }
  return [...byCoin.values()];
}

function isolatedOwnerRank(row: PositionDto): number {
  const empty = hasBotId(row.botId) ? 0 : 1_000_000_000_000;
  const opened = Date.parse(row.openedAt);
  return empty + (Number.isFinite(opened) ? opened : 0);
}

function botExistedAtOpen(bot: BotDto, openedMs: number): boolean {
  const created = Date.parse(bot.createdAt ?? '');
  if (!Number.isFinite(created) || !Number.isFinite(openedMs)) {
    return true;
  }
  return created <= openedMs + 60_000;
}

export function resolvePositionStrategy(
  row: PositionDto,
  bots: BotDto[],
): { key: string; name: string } {
  if (isExternalPosition(row) || !hasBotId(row.botId)) {
    const source = isExternalPosition(row) ? row.source! : 'Binance';
    return { key: `external:${source}`, name: deskDisplayName(source) || source };
  }
  const opened = Date.parse(row.openedAt);
  const recorded = bots.find((item) => item.id === row.botId);
  const chosen = recorded && botExistedAtOpen(recorded, opened) ? recorded : undefined;
  if (!chosen) {
    // The server already proved a bot holds this coin. A bot missing from the list does not make it hand-opened.
    return { key: 'unassigned', name: 'Unassigned strategy' };
  }
  const name = (chosen.strategyName || '').trim() || 'Unassigned strategy';
  return { key: chosen.strategyId || name, name };
}

export function groupPositionsByStrategy(
  rows: PositionDto[],
  bots: BotDto[],
): { key: string; name: string; rows: PositionDto[]; pnl: number; notional: number }[] {
  const groups = new Map<string, { key: string; name: string; rows: PositionDto[] }>();
  for (const row of isolatedOwners(rows)) {
    const { key, name } = resolvePositionStrategy(row, bots);
    const current = groups.get(key) ?? { key, name, rows: [] };
    current.rows.push(row);
    groups.set(key, current);
  }
  return [...groups.values()]
    .map((group) => ({
      ...group,
      pnl: group.rows.reduce((sum, row) => sum + (row.unrealizedPnL ?? 0), 0),
      notional: group.rows.reduce(
        (sum, row) => sum + (row.notionalUsdt || row.quantity * row.averageEntryPrice),
        0,
      ),
    }))
    .sort((a, b) => a.name.localeCompare(b.name));
}

export function uniqueOpenCoins(rows: PositionDto[]): number {
  const coins = new Set<string>();
  for (const row of rows) {
    if ((row.quantity ?? 0) > 0 && row.symbol) {
      coins.add(row.symbol.trim().toUpperCase());
    }
  }
  return coins.size;
}

export interface StrategyOccupancyRow {
  key: string;
  name: string;
  runningBots: number;
  openCoins: number;
  maxPositions: number;
  plannedRiskUsdt: number;
  plannedRiskPercent: number;
  capPercent: number;
  stopLossPercent: number | null;
  takeProfitPercent: number | null;
  riskPerTradePercent: number | null;
  maxLeverage: number | null;
}

export function strategyOccupancy(
  bots: BotDto[],
  positions: PositionDto[],
  strategies: StrategyDto[],
  available: number,
): StrategyOccupancyRow[] {
  const byId = new Map(strategies.map((row) => [row.id, row]));
  const map = new Map<string, StrategyOccupancyRow>();
  const ensure = (key: string, name: string, strategyId?: string): StrategyOccupancyRow => {
    const existing = map.get(key);
    if (existing) {
      return existing;
    }
    const strategy = (strategyId ? byId.get(strategyId) : undefined) ?? strategies.find((row) => row.name === name);
    const row: StrategyOccupancyRow = {
      key,
      name,
      runningBots: 0,
      openCoins: 0,
      maxPositions: Math.max(1, strategy?.maxSimultaneousPositions ?? 1),
      plannedRiskUsdt: 0,
      plannedRiskPercent: 0,
      capPercent: 4,
      stopLossPercent: strategy?.stopLossPercent ?? null,
      takeProfitPercent: strategy?.takeProfitPercent ?? null,
      riskPerTradePercent: strategy?.riskPerTradePercent ?? null,
      maxLeverage: strategy?.maxLeverage ?? null,
    };
    map.set(key, row);
    return row;
  };

  for (const bot of bots) {
    if (bot.status !== 'Running') {
      continue;
    }
    const key = bot.strategyId || bot.strategyName || bot.id;
    const name = (bot.strategyName || '').trim() || 'Unassigned strategy';
    ensure(key, name, bot.strategyId).runningBots += 1;
  }

  for (const group of groupPositionsByStrategy(
    isolatedOwners(positions.filter((row) => (row.quantity ?? 0) > 0)),
    bots,
  )) {
    const row = ensure(group.key, group.name, group.key);
    row.openCoins = uniqueOpenCoins(group.rows);
    row.plannedRiskUsdt = group.rows.reduce((sum, item) => sum + (item.initialRiskUsdt ?? 0), 0);
    row.plannedRiskPercent = available > 0 ? (row.plannedRiskUsdt / available) * 100 : 0;
  }

  return [...map.values()].sort((a, b) => {
    if (b.openCoins !== a.openCoins) {
      return b.openCoins - a.openCoins;
    }
    return a.name.localeCompare(b.name);
  });
}
