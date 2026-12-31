import type { BotDto, SystemHealthDto } from './trading.models';

/** `unknown` is not a problem and not an OK: nothing has reported yet. */
export type HealthTone = 'ok' | 'warn' | 'bad' | 'unknown';

export interface HealthCheckItem {
  label: string;
  detail: string;
  short: string;
  tone: HealthTone;
}

export function buildHealthChecks(input: {
  health: SystemHealthDto | null;
  /** Null until the first answer. */
  restOk: boolean | null;
  restLatencyMs: number | null;
  hubConnected: boolean;
  /** Null until the bots list has been loaded. */
  bots: Pick<BotDto, 'status' | 'lastError'>[] | null;
}): HealthCheckItem[] {
  const health = input.health;
  const running = input.bots?.some((bot) => bot.status === 'Running') ?? false;
  const riskLocked = input.bots?.some((bot) => isRiskLock(bot.lastError)) ?? false;
  const entriesBlocked = health?.liveEntryGateOpen === false || health?.entriesEnabled === false;
  const databaseOk = health?.databaseReady ?? health?.status === 'Healthy';
  const streamKnown = health?.userStreamConnected != null;
  const streamOk = health?.userStreamConnected === true;
  const marketStale = health?.exchangeReady === false || health?.reconciliationReady === false;
  const latency = input.restLatencyMs ? `${input.restLatencyMs}ms` : 'On';

  return [
    {
      label: 'Binance',
      detail: input.restOk === null ? 'Not checked' : input.restOk ? 'REST is answering' : 'Connection lost',
      short: input.restOk === null ? '—' : input.restOk ? latency : 'Lost',
      tone: input.restOk === null ? 'unknown' : input.restOk ? 'ok' : 'bad',
    },
    {
      label: 'WebSocket',
      detail: input.hubConnected ? 'Live updates on' : 'Live updates offline',
      short: input.hubConnected ? 'On' : 'Offline',
      tone: input.hubConnected ? 'ok' : 'warn',
    },
    {
      label: 'User stream',
      detail: !health ? 'Not checked' : streamKnown ? (streamOk ? 'Fills arrive live' : health.userStreamMessage || 'Polling only') : 'Not reported',
      short: !health ? '—' : streamKnown ? (streamOk ? 'Live' : 'Polling') : '—',
      tone: !streamKnown ? 'unknown' : streamOk ? 'ok' : 'warn',
    },
    {
      label: 'Trading engine',
      detail: !input.bots ? 'Not checked' : running ? 'Bots are running' : 'Idle',
      short: !input.bots ? '—' : running ? 'Running' : 'Idle',
      tone: !input.bots ? 'unknown' : 'ok',
    },
    {
      label: 'Risk manager',
      detail: riskLocked
        ? 'New entries are locked'
        : entriesBlocked
          ? health?.blockedReason || 'New entries are blocked'
          : !health || !input.bots
            ? 'Not checked'
            : 'Entries allowed',
      short: riskLocked ? 'Locked' : entriesBlocked ? 'Blocked' : !health || !input.bots ? '—' : 'Open',
      tone: riskLocked ? 'bad' : entriesBlocked ? 'warn' : !health || !input.bots ? 'unknown' : 'ok',
    },
    {
      label: 'Database',
      detail: !health ? 'Not checked' : databaseOk ? 'Healthy' : health.status,
      short: !health ? '—' : databaseOk ? 'Healthy' : health.status,
      tone: !health ? 'unknown' : databaseOk ? 'ok' : 'warn',
    },
    {
      label: 'Market data',
      detail: !health ? 'Not checked' : marketStale ? health.blockedReason || 'Stale. New entries are blocked.' : 'Fresh',
      short: !health ? '—' : marketStale ? 'Stale' : 'Fresh',
      tone: !health ? 'unknown' : marketStale ? 'warn' : 'ok',
    },
  ];
}

export function healthBadge(items: HealthCheckItem[]): { label: string; tone: HealthTone } {
  const bad = items.find((item) => item.tone === 'bad');
  if (bad) {
    return { label: bad.label === 'Risk manager' ? 'Locked' : 'Offline', tone: 'bad' };
  }
  if (items.some((item) => item.tone === 'warn')) {
    return { label: 'Degraded', tone: 'warn' };
  }
  if (items.some((item) => item.tone === 'unknown')) {
    return { label: 'Unknown', tone: 'unknown' };
  }
  return { label: 'Healthy', tone: 'ok' };
}

/** A sizing message such as "cannot be traded within the configured risk" is about one coin, not a lock. */
export function isRiskLock(lastError: string | null | undefined): boolean {
  const text = (lastError ?? '').toLowerCase();
  return text.includes('risk lock') || text.includes('consecutive loss') || text.includes('entries are locked');
}
