export type Tone = 'ok' | 'warn' | 'bad' | 'neutral';

export function money(value: number | null | undefined, digits = 2): string {
  if (value === null || value === undefined || Number.isNaN(value)) {
    return '—';
  }
  return value.toLocaleString('en-US', { minimumFractionDigits: digits, maximumFractionDigits: digits });
}

export function notionalUsdt(quantity: number | null | undefined, entry: number | null | undefined): number {
  return (quantity ?? 0) * (entry ?? 0);
}

export function qty(value: number | null | undefined): string {
  return money(value, 5);
}

export function price(value: number | null | undefined): string {
  if (value === null || value === undefined || Number.isNaN(value)) {
    return '—';
  }
  const digits = Math.abs(value) >= 100 ? 2 : Math.abs(value) >= 1 ? 4 : 6;
  return value.toLocaleString('en-US', { minimumFractionDigits: digits, maximumFractionDigits: digits });
}

export function pct(value: number | null | undefined, digits = 2): string {
  if (value === null || value === undefined || Number.isNaN(value)) {
    return '—';
  }
  const sign = value > 0 ? '+' : '';
  return `${sign}${value.toFixed(digits)}%`;
}

export function rate(value: number | null | undefined, digits = 1): string {
  if (value === null || value === undefined || Number.isNaN(value)) {
    return '—';
  }
  return `${value.toFixed(digits)}%`;
}

export function holdLabel(hours: number | null | undefined): string {
  if (hours === null || hours === undefined || Number.isNaN(hours)) {
    return '—';
  }
  if (hours < 1) {
    return `${Math.max(1, Math.round(hours * 60))}m`;
  }
  if (hours < 48) {
    return `${hours.toFixed(hours >= 10 ? 0 : 1)}h`;
  }
  return `${(hours / 24).toFixed(1)}d`;
}

export function compact(value: number | null | undefined): string {
  if (value === null || value === undefined || Number.isNaN(value)) {
    return '—';
  }
  const abs = Math.abs(value);
  if (abs >= 1_000_000_000) {
    return `${(value / 1_000_000_000).toFixed(1)}B`;
  }
  if (abs >= 1_000_000) {
    return `${(value / 1_000_000).toFixed(1)}M`;
  }
  if (abs >= 1_000) {
    return `${(value / 1_000).toFixed(1)}K`;
  }
  return money(value, 0);
}

export function pnlClass(value: number | null | undefined): string {
  if (!value) {
    return 'pnl-flat';
  }
  return value > 0 ? 'pnl-pos' : 'pnl-neg';
}

export function signedMoney(value: number | null | undefined, digits = 2): string {
  if (value === null || value === undefined || Number.isNaN(value)) {
    return '—';
  }
  const sign = value > 0 ? '+' : '';
  return `${sign}${money(value, digits)}`;
}

/** A sum where some results may not be known yet. `value` is null when rows exist and none is known. */
export interface KnownSum {
  value: number | null;
  pending: number;
}

export function knownSum(values: (number | null | undefined)[]): KnownSum {
  const known = values.filter((value): value is number => value != null && !Number.isNaN(value));
  return {
    value: values.length > 0 && known.length === 0 ? null : known.reduce((total, value) => total + value, 0),
    pending: values.length - known.length,
  };
}

/** Unknown is a dash. A star marks a sum that still misses some results. */
export function knownSumText(sum: KnownSum | null | undefined): string {
  if (!sum || sum.value === null) {
    return '—';
  }
  return signedMoney(sum.value) + (sum.pending ? ' *' : '');
}

export function knownSumUsdt(sum: KnownSum | null | undefined): string {
  if (!sum || sum.value === null) {
    return '—';
  }
  return `${signedMoney(sum.value)} USDT${sum.pending ? ' *' : ''}`;
}

export function knownSumNote(sum: KnownSum | null | undefined): string {
  return sum?.pending ? `${sum.pending} result(s) not known yet, so not in this sum` : '';
}

/** Stored fee is a cost when positive and a rebate when negative. Show as cash (paid = −). */
export function feeCash(value: number | null | undefined): number | null {
  if (value === null || value === undefined || Number.isNaN(value)) {
    return null;
  }
  return -value;
}

/** Known zero is a dollar amount. Unknown, missing asset, and mixed assets are words, never $0. */
export function feeText(value: number | null | undefined, status?: string | null, asset?: string | null): string {
  if (status === 'Known') {
    const text = signedMoney(feeCash(value ?? 0), 4);
    return asset ? `${text} ${asset}` : text;
  }
  if (status === 'AssetMissing') {
    return 'Unknown asset';
  }
  if (status === 'Uncertain') {
    return 'Uncertain';
  }
  return 'Unknown';
}

export function formatClock(date: Date, hour12 = false): string {
  return date.toLocaleString('en-US', {
    month: 'short',
    day: '2-digit',
    year: 'numeric',
    hour: '2-digit',
    minute: '2-digit',
    second: '2-digit',
    hour12,
  });
}

export function formatTime(value: string | null | undefined): string {
  if (!value) {
    return '—';
  }
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) {
    return value;
  }
  return date.toLocaleString('en-US', {
    month: 'short',
    day: '2-digit',
    hour: '2-digit',
    minute: '2-digit',
    hour12: false,
  });
}

export function isLongSide(side: string | null | undefined): boolean {
  const value = (side || '').toUpperCase();
  return value !== 'SELL' && value !== 'SHORT';
}

export function sideLabel(side: string | null | undefined): 'LONG' | 'SHORT' {
  return isLongSide(side) ? 'LONG' : 'SHORT';
}

export function holdDuration(openedAt: string | null | undefined, closedAt: string | null | undefined): string {
  if (!openedAt || !closedAt) {
    return '—';
  }
  const ms = Date.parse(closedAt) - Date.parse(openedAt);
  if (!Number.isFinite(ms) || ms < 0) {
    return '—';
  }
  const minutes = Math.round(ms / 60000);
  if (minutes < 1) {
    return '<1m';
  }
  const days = Math.floor(minutes / (60 * 24));
  const hours = Math.floor((minutes % (60 * 24)) / 60);
  const mins = minutes % 60;
  if (days > 0) {
    return `${days}d ${hours}h ${mins}m`;
  }
  if (hours > 0) {
    return `${hours}h ${mins}m`;
  }
  return `${mins}m`;
}

export function isolatedRoi(pnl: number | null | undefined, margin: number | null | undefined): string | null {
  if (pnl == null || !margin) {
    return null;
  }
  return pct((pnl / margin) * 100);
}

export function botStatus(status: string): { label: string; cls: string } {
  const key = status.toLowerCase();
  if (key.includes('run')) {
    return { label: 'RUNNING', cls: 'badge-running' };
  }
  if (key.includes('pause')) {
    return { label: 'PAUSED', cls: 'badge-paused' };
  }
  if (key.includes('lock') || key.includes('risk')) {
    return { label: 'RISK LOCKED', cls: 'badge-locked' };
  }
  if (key.includes('error') || key.includes('fail')) {
    return { label: 'ERROR', cls: 'badge-error' };
  }
  return { label: 'STOPPED', cls: 'badge-stopped' };
}

export function modeBadge(mode: string): string {
  const key = mode.toLowerCase();
  if (key.includes('live')) {
    return 'badge-live';
  }
  if (key.includes('test')) {
    return 'badge-testnet';
  }
  if (key.includes('shadow')) {
    return 'badge-shadow';
  }
  return 'badge-paper';
}

export function signalLabel(type: string): 'LONG' | 'SHORT' | 'FLAT' | 'EXIT' {
  const key = type.toLowerCase();
  if (key.includes('exit')) {
    return 'EXIT';
  }
  if (key.includes('buy') || key.includes('long') || key.includes('entry')) {
    return 'LONG';
  }
  if (key.includes('sell') || key.includes('short')) {
    return 'SHORT';
  }
  return 'FLAT';
}

export function signalMark(type: string): 'BUY' | 'SELL' | 'EXIT' | 'FLAT' {
  const label = signalLabel(type);
  if (label === 'LONG') {
    return 'BUY';
  }
  if (label === 'SHORT') {
    return 'SELL';
  }
  return label;
}
