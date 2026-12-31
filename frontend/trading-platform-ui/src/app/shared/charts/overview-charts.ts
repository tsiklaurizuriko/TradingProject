import { Component, computed, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import {
  BotDto,
  PositionDto,
  RiskProfileDto,
  StrategyDto,
  TradeDto,
  dailyPnlSeries,
  deskDisplayName,
  money,
  signedMoney,
  strategyOccupancy,
  StrategyResultDto,
  uniqueOpenCoins,
} from '../../core/trading/trading.models';

@Component({
  selector: 'app-pnl-chart',
  template: `
    <section class="panel panel-fill compact pnl-panel">
      <div class="section-head">
        <h2>PnL — Last 7 Days</h2>
        <span class="tiny" [class]="total() >= 0 ? 'pnl-pos' : 'pnl-neg'">{{ signedMoney(total()) }}</span>
      </div>
      <div class="pnl-week">
        @for (row of series(); track row.date) {
          <div class="pnl-day">
            <span class="pnl-amt tiny" [class]="row.pnl > 0 ? 'pnl-pos' : row.pnl < 0 ? 'pnl-neg' : 'muted'">{{ barLabel(row.pnl) }}</span>
            <div class="pnl-track">
              <span
                class="pnl-stick"
                [class.is-pos]="row.pnl > 0"
                [class.is-neg]="row.pnl < 0"
                [class.is-flat]="row.pnl === 0"
                [style.height.px]="stick(row.pnl)"
              ></span>
            </div>
            <span class="tiny">{{ dow(row.date) }}</span>
          </div>
        }
      </div>
    </section>
  `,
})
export class PnlChartComponent {
  readonly trades = input<TradeDto[]>([]);
  readonly days = input<{ date: string; pnL: number }[] | null>(null);
  readonly extraToday = input(0);
  readonly signedMoney = signedMoney;
  readonly series = computed(() => {
    const preset = this.days();
    if (preset?.length) {
      let cumulative = 0;
      return preset.map((row) => {
        const pnl = Number((row as { pnL?: number; pnl?: number }).pnL ?? (row as { pnl?: number }).pnl ?? 0);
        cumulative += pnl;
        return { date: row.date, pnl, cumulative, balance: cumulative };
      });
    }
    return dailyPnlSeries(this.trades(), 7, this.extraToday());
  });
  readonly total = computed(() => this.series().at(-1)?.cumulative ?? 0);

  stick(pnl: number): number {
    const peak = Math.max(1, ...this.series().map((row) => Math.abs(row.pnl)));
    if (pnl === 0) {
      return 6;
    }
    return Math.max(10, Math.round((Math.abs(pnl) / peak) * 132));
  }

  barLabel(pnl: number): string {
    if (!pnl) {
      return '0';
    }
    const abs = Math.abs(pnl);
    const sign = pnl > 0 ? '+' : '-';
    if (abs >= 1000) {
      return `${sign}${(abs / 1000).toFixed(1)}k`;
    }
    return `${sign}${abs.toFixed(abs >= 10 ? 0 : 1)}`;
  }

  dow(date: string): string {
    const day = new Date(`${date}T00:00:00Z`);
    return day.toLocaleDateString('en-US', { weekday: 'short', timeZone: 'UTC' });
  }
}

@Component({
  selector: 'app-allocation-chart',
  template: `
    <section class="panel compact alloc-panel">
      <div class="alloc-head">
        <h2>Account Overview</h2>
        <svg class="alloc-ring" viewBox="0 0 42 42" width="56" height="56" aria-label="Account allocation">
          <circle cx="21" cy="21" r="15.9" fill="none" stroke="#1e2b40" stroke-width="6" />
          <circle cx="21" cy="21" r="15.9" fill="none" stroke="#1677ff" stroke-width="6" [attr.stroke-dasharray]="dash().available" stroke-dashoffset="0" />
          <circle cx="21" cy="21" r="15.9" fill="none" stroke="#ffb020" stroke-width="6" [attr.stroke-dasharray]="dash().used" [attr.stroke-dashoffset]="dash().usedOffset" />
          <circle cx="21" cy="21" r="15.9" fill="none" [attr.stroke]="pnlAbs() >= 0 ? '#00c853' : '#ff3d57'" stroke-width="6" [attr.stroke-dasharray]="dash().pnl" [attr.stroke-dashoffset]="dash().pnlOffset" />
        </svg>
      </div>
      <div class="alloc-legend">
        <div class="alloc-row">
          <span class="alloc-name"><span class="swatch" style="background:#1677ff"></span>Available</span>
          <strong class="num">{{ pct(available()) }}</strong>
          <span class="num alloc-amt">{{ money(availableAbs()) }}</span>
        </div>
        <div class="alloc-row">
          <span class="alloc-name"><span class="swatch" style="background:#ffb020"></span>Used margin</span>
          <strong class="num">{{ pct(used()) }}</strong>
          <span class="num alloc-amt">{{ money(usedAbs()) }}</span>
        </div>
        <div class="alloc-row">
          <span class="alloc-name"><span class="swatch" [style.background]="pnlAbs() >= 0 ? '#00c853' : '#ff3d57'"></span>Unrealized PnL</span>
          <strong class="num" [class]="pnlAbs() >= 0 ? 'pnl-pos' : 'pnl-neg'">{{ pct(pnl()) }}</strong>
          <span class="num alloc-amt" [class]="pnlAbs() >= 0 ? 'pnl-pos' : 'pnl-neg'">{{ money(pnlAbs()) }}</span>
        </div>
      </div>
    </section>
  `,
})
export class AllocationChartComponent {
  readonly availableAbs = input(0);
  readonly usedAbs = input(0);
  readonly pnlAbs = input(0);
  readonly money = money;
  readonly total = computed(() => Math.max(this.availableAbs() + this.usedAbs() + Math.abs(this.pnlAbs()), 1));
  readonly available = computed(() => (this.availableAbs() / this.total()) * 100);
  readonly used = computed(() => (this.usedAbs() / this.total()) * 100);
  readonly pnl = computed(() => (Math.abs(this.pnlAbs()) / this.total()) * 100);
  readonly dash = computed(() => {
    const circ = 100;
    const a = this.available();
    const u = this.used();
    const p = this.pnl();
    return {
      available: `${a} ${circ - a}`,
      used: `${u} ${circ - u}`,
      usedOffset: -a,
      pnl: `${p} ${circ - p}`,
      pnlOffset: -(a + u),
    };
  });
  pct(value: number): string {
    return `${value.toFixed(1)}%`;
  }
}

@Component({
  selector: 'app-goal-progress',
  template: `
    <article class="card metric-card goal-kpi">
      <div class="metric-label">
        <span class="metric-icon">$</span>
        Monthly Goal
      </div>
      <div class="metric-value">{{ goalLabel() }}</div>
      <div class="metric-sub">{{ pct.toFixed(1) }}% this month</div>
      <div class="progress"><span [style.width.%]="Math.min(pct, 100)"></span></div>
    </article>
  `,
})
export class GoalProgressComponent {
  readonly current = input(0);
  readonly target = input(1000);
  readonly deposited = input(0);
  readonly profit = input(0);
  readonly money = money;
  readonly signedMoney = signedMoney;
  readonly Math = Math;
  get pct(): number {
    return this.target() ? (this.current() / this.target()) * 100 : 0;
  }
  goalLabel(): string {
    return `${this.signedMoney(this.current())} / $${this.money(this.target())}`;
  }
}

@Component({
  selector: 'app-risk-overview',
  imports: [RouterLink],
  template: `
    <section class="panel panel-fill compact risk-overview">
      <div class="section-head">
        <h2>Risk</h2>
        @if (!showBook()) {
          <a class="tiny" routerLink="/performance">Strategy results →</a>
        }
      </div>
      <div class="risk-split" [class.is-compact]="!showBook()">
        <div class="risk-metrics">
          <div class="risk-row">
            <span>Available <strong>{{ money(available()) }}</strong></span>
          </div>
          <div class="risk-row">
            <span>Margin <strong>Isolated</strong></span>
          </div>
          <div class="risk-row">
            <span>Today's PnL <strong [class]="todaysPnL() >= 0 ? 'pnl-pos' : 'pnl-neg'">{{ signedMoney(todaysPnL()) }}</strong></span>
          </div>
          <div class="risk-row">
            <span>Open planned risk <strong>{{ money(totalOpenRisk()) }} · {{ pctLabel(totalOpenRiskPct()) }}</strong></span>
          </div>
          <div class="risk-row">
            <span>Open Positions <strong>{{ uniqueCoins() }}</strong></span>
          </div>
          <div class="risk-row">
            <span>Consecutive losses <strong>{{ consecutiveLosses() }}</strong></span>
          </div>
          <div class="risk-row">
            <span>Risk Lock <strong>{{ locked() ? 'ON' : 'Off' }}</strong></span>
          </div>
        </div>
        @if (showBook()) {
        <div class="risk-book">
          @if (rows().length === 0) {
            <p class="tiny muted">No running strategies.</p>
          } @else {
            <div class="risk-table">
              <div class="risk-table-head">
                <span>Strategies</span>
                <span>SL / TP</span>
                <span>Open</span>
                <span>W / L</span>
                <span>PnL</span>
              </div>
              @for (row of rows(); track row.key) {
                <div
                  class="risk-table-row"
                  [class.is-full]="!row.historical && row.maxPositions != null && row.openCoins >= row.maxPositions"
                  [title]="strategyTitle(row)"
                >
                  <span class="risk-strategy-name" [title]="row.name">{{ row.name }}</span>
                  <span class="num">{{ bookLabel(row) }}</span>
                  @if (row.external) {
                    @if (row.maxPositions != null) {
                      <strong class="num">{{ row.openCoins }}/{{ row.maxPositions }}</strong>
                    } @else {
                      <strong class="num">{{ row.openCoins }}</strong>
                    }
                  } @else if (row.historical) {
                    <span class="num muted">—</span>
                  } @else {
                    <strong class="num">{{ row.openCoins }}/{{ row.maxPositions }}</strong>
                  }
                  <span class="num wl">
                    <span [class]="row.wins ? 'pnl-pos' : 'muted'">{{ countLabel(row.wins) }}</span>
                    <span class="muted">/</span>
                    <span [class]="row.losses ? 'pnl-neg' : 'muted'">{{ countLabel(row.losses) }}</span>
                  </span>
                  <span class="num" [class]="pnlClass(row.pnl)">{{ pnlAmount(row.pnl) }}</span>
                </div>
              }
            </div>
          }
        </div>
        }
      </div>
    </section>
  `,
})
export class RiskOverviewComponent {
  readonly showBook = input(true);
  readonly risk = input<RiskProfileDto | null>(null);
  readonly strategies = input<StrategyDto[]>([]);
  readonly available = input(0);
  readonly todaysPnL = input(0);
  readonly positions = input<PositionDto[]>([]);
  readonly bots = input<BotDto[]>([]);
  readonly consecutiveLosses = input(0);
  readonly locked = input(false);
  readonly strategyResults = input<StrategyResultDto[] | null>(null);
  readonly money = money;
  readonly signedMoney = signedMoney;
  readonly occupancy = computed(() =>
    strategyOccupancy(this.bots(), this.positions(), this.strategies(), this.available()),
  );
  readonly rows = computed(() => {
    const results = this.strategyResults();
    const loaded = results !== null;
    const byName = new Map((results ?? []).map((row) => [row.name.trim().toLowerCase(), row]));
    const used = new Set<string>();
    const books = (results ?? [])
      .filter((row) => row.externalBook)
      .map((row) => {
        used.add(row.name.trim().toLowerCase());
        return {
          key: `book:${row.name}`,
          name: deskDisplayName(row.name),
          openCoins: row.openEntries,
          maxPositions: row.maxPositions ?? null,
          stopLossPercent: row.stopLossPercent ?? null,
          takeProfitPercent: row.takeProfitPercent ?? null,
          riskPerTradePercent: null,
          maxLeverage: null,
          plannedRiskUsdt: 0,
          plannedRiskPercent: 0,
          entries: row.entries,
          wins: row.wins,
          losses: row.losses,
          openEntries: row.openEntries,
          pnl: row.realizedPnL,
          unrealized: row.unrealizedPnL,
          historical: false,
          external: true,
          firstHistorical: false,
        };
      });
    const running = this.occupancy().map((row) => {
      const hit = byName.get(row.name.trim().toLowerCase());
      if (hit) {
        used.add(hit.name.trim().toLowerCase());
      }
      return {
        key: row.key,
        name: row.name,
        openCoins: row.openCoins,
        maxPositions: row.maxPositions,
        stopLossPercent: row.stopLossPercent,
        takeProfitPercent: row.takeProfitPercent,
        riskPerTradePercent: row.riskPerTradePercent,
        maxLeverage: row.maxLeverage,
        plannedRiskUsdt: row.plannedRiskUsdt,
        plannedRiskPercent: row.plannedRiskPercent,
        entries: loaded ? (hit?.entries ?? 0) : null,
        wins: loaded ? (hit?.wins ?? 0) : null,
        losses: loaded ? (hit?.losses ?? 0) : null,
        openEntries: loaded ? (hit?.openEntries ?? 0) : null,
        pnl: loaded ? (hit?.realizedPnL ?? 0) : null,
        unrealized: loaded ? (hit?.unrealizedPnL ?? 0) : null,
        historical: false,
        external: false,
        firstHistorical: false,
      };
    });
    const extra = (results ?? [])
      .filter((row) => !used.has(row.name.trim().toLowerCase()) && row.entries > 0)
      .map((row, index) => {
        const match = this.strategies().find((item) => item.name.trim().toLowerCase() === row.name.trim().toLowerCase());
        return {
        key: `history:${row.name}`,
        name: row.name,
        openCoins: 0,
        maxPositions: 0,
        stopLossPercent: match?.stopLossPercent ?? null,
        takeProfitPercent: match?.takeProfitPercent ?? null,
        maxLeverage: match?.maxLeverage ?? null,
        plannedRiskUsdt: 0,
        plannedRiskPercent: 0,
        entries: row.entries,
        wins: row.wins,
        losses: row.losses,
        openEntries: row.openEntries,
        pnl: row.realizedPnL,
        unrealized: row.unrealizedPnL,
        historical: true,
        external: false,
        firstHistorical: index === 0,
      };
      });
    return [...books, ...running, ...extra];
  });
  readonly uniqueCoins = computed(() => uniqueOpenCoins(this.positions()));
  readonly totalOpenRisk = computed(() =>
    this.positions().reduce((sum, row) => sum + (row.initialRiskUsdt ?? 0), 0),
  );
  readonly totalOpenRiskPct = computed(() => {
    const available = this.available();
    return available > 0 ? (this.totalOpenRisk() / available) * 100 : 0;
  });
  bookLabel(row: { stopLossPercent?: number | null; takeProfitPercent?: number | null }): string {
    if (row.stopLossPercent == null) {
      return '—';
    }
    if (row.takeProfitPercent == null) {
      return `${row.stopLossPercent}% / —`;
    }
    return `${row.stopLossPercent}% / ${row.takeProfitPercent}%`;
  }

  pctLabel(value: number | null | undefined): string {
    if (value === null || value === undefined || Number.isNaN(value)) {
      return '—';
    }
    return `${value.toFixed(1)}%`;
  }

  countLabel(value: number | null): string {
    if (value === null || this.strategyResults() === null) {
      return '—';
    }
    return String(value);
  }

  pnlAmount(value: number | null): string {
    if (value === null || this.strategyResults() === null) {
      return '—';
    }
    return this.signedMoney(value);
  }

  pnlClass(value: number | null): string {
    if (value === null || value === 0 || this.strategyResults() === null) {
      return 'muted';
    }
    return value > 0 ? 'pnl-pos' : 'pnl-neg';
  }

  strategyTitle(row: {
    historical: boolean;
    openCoins: number;
    maxPositions: number | null;
    entries: number | null;
    wins: number | null;
    losses: number | null;
    openEntries: number | null;
    unrealized: number | null;
  }): string {
    const parts: string[] = [];
    if (!row.historical && row.maxPositions != null && row.openCoins > row.maxPositions) {
      parts.push('Existing Isolated stays until it closes. New coins are blocked.');
    }
    if (row.entries !== null) {
      parts.push(`${row.entries} entries. Stop and take-profit orders are not counted.`);
    }
    if (row.wins !== null && row.losses !== null) {
      parts.push(`${row.wins} won, ${row.losses} lost.`);
    }
    if (row.openEntries) {
      parts.push(`${row.openEntries} still open.`);
    }
    if (row.unrealized) {
      parts.push(`Open unrealized ${this.signedMoney(row.unrealized)}.`);
    }
    return parts.join(' ');
  }
}
