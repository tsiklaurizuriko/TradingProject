export interface RiskProfileDto {
  id: string;
  name: string;
  riskPerTradePercent: number;
  stopLossPercent: number;
  takeProfitPercent: number;
  maxLeverage: number;
  maxDailyLossPercent: number;
  maxPortfolioRiskPercent: number;
  maxSimultaneousPositions: number;
  maxConsecutiveLosses: number;
  cooldownMinutes: number;
  minimumLiquidationSafetyBufferPercent: number;
  isActive: boolean;
  allowLive: boolean;
  isSystem: boolean;
  maxWeeklyLossPercent: number;
  maxDrawdownPercent: number;
}

export interface SaveRiskProfileRequest {
  riskPerTradePercent: number;
  stopLossPercent: number;
  takeProfitPercent: number;
  maxLeverage: number;
  maxDailyLossPercent: number;
  maxPortfolioRiskPercent: number;
  maxSimultaneousPositions: number;
  maxConsecutiveLosses: number;
  cooldownMinutes: number;
  minimumLiquidationSafetyBufferPercent: number;
  allowLive: boolean;
  /** Omitted keeps the stored value. Zero turns the halt off. */
  maxWeeklyLossPercent?: number;
  maxDrawdownPercent?: number;
}

export interface RiskPreviewDto {
  profileName: string;
  availableBalance: number;
  riskPerTradePercent: number;
  riskAmount: number;
  entryPrice: number;
  stopLossPercent: number;
  stopLossPrice: number;
  takeProfitPercent: number;
  takeProfitPrice: number;
  positionNotional: number;
  leverage: number;
  isolatedMargin: number;
  estimatedFee: number;
  estimatedEntryFee?: number;
  estimatedExitFee?: number;
  estimatedSlippage: number;
  estimatedTotalRisk: number;
  liquidationPrice: number;
  portfolioRiskBefore?: number;
  portfolioRiskAfter?: number;
  allowed: boolean;
  reason: string;
}

export function previewRisk(
  row: Pick<RiskProfileDto, 'riskPerTradePercent' | 'stopLossPercent' | 'takeProfitPercent' | 'maxLeverage'>,
  available: number,
  price = 100_000,
): {
  risk: number;
  notional: number;
  margin: number;
  stopPrice: number;
  takePrice: number;
} {
  const r = Math.max(0, row.riskPerTradePercent ?? 0);
  const sl = Math.max(0, row.stopLossPercent ?? 0);
  const tp = Math.max(0, row.takeProfitPercent ?? 0);
  const leverage = Math.max(1, row.maxLeverage ?? 1);
  const risk = (available * r) / 100;
  const notional = sl > 0 ? risk / (sl / 100) : 0;
  return {
    risk,
    notional,
    margin: notional / leverage,
    stopPrice: price * (1 - sl / 100),
    takePrice: price * (1 + tp / 100),
  };
}
