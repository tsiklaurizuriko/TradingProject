export interface TickerDto {
  symbol: string;
  displayName: string;
  marketCapRank: number;
  price: number;
  timestamp: string;
}

export interface MarketQuoteDto {
  symbol: string;
  displayName: string;
  marketCapRank: number;
  price: number;
  changePercent24h: number;
  quoteVolume: number;
  timestamp: string;
  highPrice24h?: number;
  lowPrice24h?: number;
  trades24h?: number;
  scanScore?: number;
  spreadBps?: number;
  fundingRate?: number;
  volatilityPercent?: number;
  openInterest?: number;
  eligible?: boolean;
  eligibilityReason?: string;
  watchable?: boolean;
  contractType?: string;
}

export interface KlineBarDto {
  time: number;
  open: number;
  high: number;
  low: number;
  close: number;
  volume: number;
}
