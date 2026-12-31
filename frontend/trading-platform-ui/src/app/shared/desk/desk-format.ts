export function deskPrice(value: number | null | undefined): string {
  if (value == null || Number.isNaN(value) || value === 0) {
    return '—';
  }
  const digits = value >= 100 ? 2 : value >= 1 ? 4 : 6;
  return value.toLocaleString(undefined, { maximumFractionDigits: digits });
}

export function deskBase(coin: string): string {
  return coin.replace(/(USDT|USDC)$/i, '') || coin;
}

export function deskWhen(value: string): string {
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) {
    return value;
  }
  return date.toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' });
}

export function deskOrderLabel(state: string): string {
  switch (state) {
    case 'Filled':
      return 'Order filled';
    case 'Sent':
      return 'Order sent';
    case 'Closed':
      return 'Position closed';
    case 'Rejected':
      return 'Risk rejected';
    default:
      return 'No order';
  }
}
