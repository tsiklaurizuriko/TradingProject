export interface StrategyDto {
  id: string;
  name: string;
  description: string;
  version: number;
  timeframe: string;
  appliesToAllSymbols: boolean;
  allowedSymbols: string[];
  templateKey: string;
  templateLabel: string;
  allowedSide: string;
  blurb: string;
  emaFast: number;
  emaSlow: number;
  rsiPeriod: number;
  rsiMinimum: number;
  rsiLongMax: number;
  rsiOversold: number;
  rsiOverbought: number;
  macdFast: number;
  macdSlow: number;
  macdSignal: number;
  bbPeriod: number;
  bbStdDev: number;
  donchianLength: number;
  requireVolume: boolean;
  volumeLookback: number;
  minAtrPercent: number;
  maxAtrPercent: number;
  versionUsed: boolean;
  isEnabled: boolean;
  validationStatus: string;
  supportedTimeframes: string[];
  supportedDirections: string[];
  dataDependencies?: string;
  entryLookback?: number;
  exitLookback?: number;
  atrPeriod?: number;
  atrStopMultiplier?: number;
  trendEmaPeriod?: number;
  volumeFilterEnabled?: boolean;
  relativeVolumePeriod?: number;
  minimumRelativeVolume?: number;
  maxVwapDistanceAtr?: number;
  stopAtrMultiplier?: number;
  volatilityLookback?: number;
  compressionPercentile?: number;
  atrExpansionLookback?: number;
  breakoutRelativeVolume?: number;
  supertrendPeriod?: number;
  supertrendMultiplier?: number;
  adxPeriod?: number;
  minimumAdx?: number;
  family?: string;
  nearMiss?: boolean;
  paperEnabled?: boolean;
  liveEnabled?: boolean;
  hypothesisId?: string;
  riskProfileId?: string | null;
  stopLossPercent?: number;
  takeProfitPercent?: number;
  riskPerTradePercent?: number;
  maxLeverage?: number;
  maxSimultaneousPositions?: number;
  maxConsecutiveLosses?: number;
  cooldownMinutes?: number;
}

export interface PriceActionCandidateArmDto {
  templateKey: string;
  name: string;
  hypothesisId: string;
  failure: string;
  candidateEnabled: boolean;
  strategyEnabled: boolean;
  strategyId?: string | null;
}

export interface PriceActionArmDto {
  enabled: boolean;
  paperEnabled: boolean;
  liveEnabled: boolean;
  globalLive: boolean;
  candidates: PriceActionCandidateArmDto[];
}

export interface SetPriceActionArmRequest {
  enabled?: boolean;
  paperEnabled?: boolean;
  liveEnabled?: boolean;
  templateKey?: string;
  candidateEnabled?: boolean;
}

export interface SaveStrategyRequest {
  name: string;
  description: string;
  timeframe: string;
  appliesToAllSymbols: boolean;
  symbols: string[];
  templateKey: string;
  allowedSide: string;
  emaFast: number;
  emaSlow: number;
  rsiPeriod: number;
  rsiMinimum: number;
  rsiLongMax: number;
  rsiOversold: number;
  rsiOverbought: number;
  macdFast: number;
  macdSlow: number;
  macdSignal: number;
  bbPeriod: number;
  bbStdDev: number;
  donchianLength: number;
  requireVolume: boolean;
  volumeLookback: number;
  minAtrPercent: number;
  maxAtrPercent: number;
  entryLookback?: number;
  exitLookback?: number;
  atrPeriod?: number;
  atrStopMultiplier?: number;
  trendEmaPeriod?: number;
  volumeFilterEnabled?: boolean;
  relativeVolumePeriod?: number;
  minimumRelativeVolume?: number;
  maxVwapDistanceAtr?: number;
  stopAtrMultiplier?: number;
  volatilityLookback?: number;
  compressionPercentile?: number;
  atrExpansionLookback?: number;
  breakoutRelativeVolume?: number;
  supertrendPeriod?: number;
  supertrendMultiplier?: number;
  adxPeriod?: number;
  minimumAdx?: number;
}

export interface StrategyPreviewBarDto {
  time: string;
  signal: string;
  close: number;
  reason: string;
}

export interface StrategyPreviewDto {
  strategyId: string;
  name: string;
  templateKey: string;
  symbol: string;
  timeframe: string;
  lastSignal: string;
  lastReason: string;
  bars: StrategyPreviewBarDto[];
}

export interface CrossSectionalReversalVariantDto {
  key: string;
  name: string;
  feature: string;
  status: string;
  enabled: boolean;
}

export interface CrossSectionalReversalStatusDto {
  strategyKey: string;
  family: string;
  variants: CrossSectionalReversalVariantDto[];
  status: string;
  enabled: boolean;
  universe: string;
  minimumUniverse: number;
  historyBarsRequired: number;
  rankingClock: string;
  topDecilePercent: number;
  bottomDecilePercent: number;
  validationStatus: string;
  paperStatus: string;
  liveStatus: string;
  notice: string;
  manifestSha256: string;
  rankingVersion: string;
  productionApproval: string;
  liveApproved: string;
  globalLiveTradingEnabled: boolean;
  maxLongPositions: number;
  maxShortPositions: number;
  maxTotalPositions: number;
  maxCrossSectionalRiskPercent: number;
  maxPerPositionRiskPercent: number;
  maxLeverage: number;
}
