import { Component, DestroyRef, computed, inject, input, signal } from '@angular/core';
import { TradingService } from '../../core/trading/trading.service';
import {
  UnexplainedPumpCheck,
  UnexplainedPumpDesk,
  UnexplainedPumpPosition,
  knownSum,
  knownSumNote,
  knownSumUsdt,
  pnlClass,
  pumpClosedPositions,
  pumpOpenPositions,
  pumpTimeLeft,
  pumpWaitingChecks,
  signedMoney,
} from '../../core/trading/trading.models';
import { deskBase, deskOrderLabel, deskPrice, deskWhen } from '../../shared/desk/desk-format';
import { startDeskPoll } from '../../shared/desk/desk-poll';

type PumpTab = 'open' | 'waiting' | 'history' | 'checks';

@Component({
  selector: 'app-pump-shorts-page',
  template: `
    @if (!embedded()) {
      <header class="page-header">
        <div>
          <h1>Pump Short Bot</h1>
        </div>
        <div class="header-actions">
          <span class="badge" [class.badge-running]="enabled()" [class.badge-stopped]="!enabled()">{{ desk() ? (enabled() ? 'Scanning' : 'Stopped') : error() ? 'Unknown' : 'Loading…' }}</span>
          @if (desk()?.lastScanUtc) { <span class="tiny">Last scan {{ when(desk()!.lastScanUtc!) }}</span> }
          <button type="button" class="btn" [class.danger]="enabled()" [disabled]="busy() || !desk()" (click)="toggle()">
            {{ enabled() ? 'Stop' : 'Start' }}
          </button>
        </div>
      </header>
    }

    @if (error()) {
      <section class="panel">{{ error() }}</section>
    }
    @if (!desk()) {
      @if (!error()) { <section class="panel">Loading pump shorts…</section> }
    } @else {
      <section class="kpis">
        <article class="card kpi">
          <span>Open shorts</span>
          <strong>{{ open().length }}</strong>
          <small [class]="pnlClass(openPnl().value)" [title]="knownSumNote(openPnl())">{{ knownSumUsdt(openPnl()) }} unrealized</small>
        </article>
        <article class="card kpi">
          <span>Realized PnL</span>
          <strong [class]="pnlClass(closedPnl().value)" [title]="knownSumNote(closedPnl())">{{ knownSumUsdt(closedPnl()) }}</strong>
          <small>{{ settled().length }} closed with a known result</small>
        </article>
        <article class="card kpi">
          <span>Win rate</span>
          <strong>{{ winRate() }}</strong>
          <small>{{ wins() }} won · {{ settled().length - wins() }} lost</small>
        </article>
        <article class="card kpi">
          <span>Waiting</span>
          <strong>{{ waiting().length }}</strong>
          <small>waiting</small>
        </article>
      </section>

      <nav class="tabs pump-nav" role="tablist">
        <button type="button" [class.is-on]="tab() === 'open'" (click)="tab.set('open')">Open <span class="count">{{ open().length }}</span></button>
        <button type="button" [class.is-on]="tab() === 'waiting'" (click)="tab.set('waiting')">Waiting <span class="count">{{ waiting().length }}</span></button>
        <button type="button" [class.is-on]="tab() === 'history'" (click)="tab.set('history')">History <span class="count">{{ history().length }}</span></button>
        <button type="button" [class.is-on]="tab() === 'checks'" (click)="tab.set('checks')">Scan log <span class="count">{{ checks().length }}</span></button>
      </nav>

      <section class="panel">
        <div class="table-wrap">
          @switch (tab()) {
            @case ('open') {
              <table class="data-table">
                <thead><tr><th>Coin</th><th>Side</th><th class="num">Entry</th><th class="num">Mark</th><th class="num">Qty</th><th class="num">PnL</th><th class="num">High</th><th class="num">Under high</th><th>Opened</th></tr></thead>
                <tbody>
                  @if (!open().length) { <tr><td colspan="9" class="tiny">No pump short is open.</td></tr> }
                  @for (row of open(); track row.coin + row.openedAt) {
                    <tr>
                      <td><strong>{{ base(row.coin) }}</strong></td>
                      <td><span class="badge badge-short">Short</span></td>
                      <td class="num">{{ price(row.entry) }}</td>
                      <td class="num">{{ price(row.mark) }}</td>
                      <td class="num">{{ row.quantity ? price(row.quantity) : '—' }}</td>
                      <td class="num" [class]="row.pnlKnown ? pnlClass(row.pnl) : ''">{{ result(row) }}</td>
                      <td class="num">{{ price(row.pumpHigh) }}</td>
                      <td class="num">{{ underHigh(row.mark ?? row.entry, row.pumpHigh) }}</td>
                      <td>{{ when(row.openedAt) }}</td>
                    </tr>
                  }
                </tbody>
              </table>
            }
            @case ('waiting') {
              <table class="data-table">
                <thead><tr><th>Coin</th><th>Status</th><th class="num">Price</th><th class="num">High</th><th class="num">Under high</th><th>Why it is waiting</th><th>Time left</th><th>Seen</th></tr></thead>
                <tbody>
                  @if (!waiting().length) { <tr><td colspan="8" class="tiny">No coin is waiting for a short.</td></tr> }
                  @for (row of waiting(); track row.coin) {
                    <tr>
                      <td><strong>{{ base(row.coin) }}</strong></td>
                      <td><span class="badge badge-paused">{{ orderLabel(row.orderState) }}</span></td>
                      <td class="num">{{ row.entry ? price(row.entry) : '—' }}</td>
                      <td class="num">{{ row.pumpHigh ? price(row.pumpHigh) : '—' }}</td>
                      <td class="num">{{ underHigh(row.entry, row.pumpHigh) }}</td>
                      <td class="detail">{{ riseLine(row) }}. {{ row.reason }}</td>
                      <td class="nowrap">{{ timeLeft(row.validUntil) }}</td>
                      <td class="nowrap">{{ when(row.at) }}</td>
                    </tr>
                  }
                </tbody>
              </table>
            }
            @case ('history') {
              <table class="data-table">
                <thead><tr><th>Coin</th><th class="num">Entry</th><th class="num">High</th><th class="num">Qty</th><th class="num">Result</th><th>Detail</th><th>Opened</th></tr></thead>
                <tbody>
                  @if (!history().length) { <tr><td colspan="7" class="tiny">No pump short has closed yet.</td></tr> }
                  @for (row of history(); track row.coin + row.openedAt) {
                    <tr>
                      <td><strong>{{ base(row.coin) }}</strong></td>
                      <td class="num">{{ price(row.entry) }}</td>
                      <td class="num">{{ price(row.pumpHigh) }}</td>
                      <td class="num">{{ row.quantity ? price(row.quantity) : '—' }}</td>
                      <td class="num" [class]="row.pnlKnown ? pnlClass(row.pnl) : ''">{{ result(row) }}</td>
                      <td class="detail">{{ row.closeReason || 'Closed' }}</td>
                      <td class="nowrap">{{ when(row.openedAt) }}</td>
                    </tr>
                  }
                </tbody>
              </table>
            }
            @case ('checks') {
              <table class="data-table">
                <thead><tr><th>Time</th><th>Coin</th><th>Signal</th><th>Order</th><th class="num">Rise</th><th class="num">Price</th><th class="num">Stop</th><th class="num">Target</th><th>Reason</th></tr></thead>
                <tbody>
                  @if (!checks().length) { <tr><td colspan="9" class="tiny">The scanner has not checked a pumped coin yet.</td></tr> }
                  @for (row of checks(); track row.coin + row.at) {
                    <tr>
                      <td class="nowrap">{{ when(row.at) }}</td>
                      <td><strong>{{ base(row.coin) }}</strong></td>
                      <td>{{ row.signal }}</td>
                      <td><span class="badge" [class.badge-ok]="row.orderState === 'Filled'" [class.badge-error]="row.orderState === 'Rejected'" [class.badge-stopped]="row.orderState !== 'Filled' && row.orderState !== 'Rejected'">{{ orderLabel(row.orderState) }}</span></td>
                      <td class="num">{{ row.rise ? '+' + round(row.rise * 100) + '%' : '—' }}</td>
                      <td class="num">{{ row.entry ? price(row.entry) : '—' }}</td>
                      <td class="num">{{ price(row.stop) }}</td>
                      <td class="num">{{ price(row.takeProfit) }}</td>
                      <td class="detail">{{ row.reason }}</td>
                    </tr>
                  }
                </tbody>
              </table>
            }
          }
        </div>
      </section>
    }
  `,
  styles: `
    .header-actions { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
    .tiny { color: var(--text-secondary); font-size: 12px; }
    .kpis { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 12px; margin: 14px 0; }
    .kpi { display: grid; gap: 4px; }
    .kpi span, .kpi small { color: var(--text-secondary); font-size: 12px; }
    .kpi strong { font-size: 22px; font-variant-numeric: tabular-nums; }
    .pump-nav { width: fit-content; max-width: 100%; overflow-x: auto; margin-bottom: 12px; }
    .pump-nav .count { margin-left: 6px; padding: 1px 7px; border-radius: 999px; background: var(--bg-secondary); font-size: 11px; color: var(--text-secondary); }
    .table-wrap { overflow-x: auto; }
    .detail { white-space: normal; min-width: 260px; max-width: 560px; }
    .nowrap { white-space: nowrap; }
    @media (max-width: 900px) { .kpis { grid-template-columns: repeat(2, minmax(0, 1fr)); } }
  `,
})
export class PumpShortsPage {
  readonly embedded = input(false);
  private readonly trading = inject(TradingService);
  readonly desk = signal<UnexplainedPumpDesk | null>(null);
  readonly error = signal<string | null>(null);
  readonly busy = signal(false);
  readonly tab = signal<PumpTab>('open');
  readonly pnlClass = pnlClass;
  readonly knownSumNote = knownSumNote;
  readonly knownSumUsdt = knownSumUsdt;
  private loadSeq = 0;
  private appliedSeq = 0;
  readonly timeLeft = pumpTimeLeft;

  readonly enabled = computed(() => this.desk()?.enabled === true);
  readonly positions = computed(() => this.desk()?.positions ?? []);
  readonly checks = computed(() => [...(this.desk()?.decisions ?? [])].sort((a, b) => Date.parse(b.at) - Date.parse(a.at)));
  readonly open = computed(() => pumpOpenPositions(this.positions()));
  readonly history = computed(() => pumpClosedPositions(this.positions()));
  readonly waiting = computed(() => pumpWaitingChecks(this.positions(), this.desk()?.decisions ?? [], this.desk()?.lastScanUtc));
  readonly settled = computed(() => this.history().filter(row => row.pnlKnown && row.pnl != null));
  readonly wins = computed(() => this.settled().filter(row => (row.pnl ?? 0) > 0).length);
  readonly openPnl = computed(() => knownSum(this.open().map(row => (row.pnlKnown ? row.pnl : null))));
  readonly closedPnl = computed(() => knownSum(this.history().map(row => (row.pnlKnown ? row.pnl : null))));

  constructor() {
    startDeskPoll(inject(DestroyRef), () => this.load(), this.trading.desksChanged);
  }

  winRate(): string {
    const total = this.settled().length;
    return total ? `${Math.round((this.wins() / total) * 100)}%` : '—';
  }

  result(row: UnexplainedPumpPosition): string {
    if (!row.pnlKnown || row.pnl == null) {
      return row.open ? '—' : 'Pending';
    }
    return signedMoney(row.pnl);
  }

  underHigh(value: number | null | undefined, high: number | null | undefined): string {
    if (!value || !high) return '—';
    return `${Math.round((1 - value / high) * 100)}%`;
  }

  riseLine(card: UnexplainedPumpCheck): string {
    const percent = Math.round((card.rise || 0) * 100);
    const span = card.daySpan === 2 ? '2 days' : '24 hours';
    return percent > 0 ? `Up ${percent}% in ${span}` : 'Rise checked';
  }

  round(value: number): number {
    return Math.round(value);
  }

  orderLabel(state: string): string {
    return deskOrderLabel(state);
  }

  price(value: number | null | undefined): string {
    return deskPrice(value);
  }

  base(coin: string): string {
    return deskBase(coin);
  }

  when(value: string): string {
    return deskWhen(value);
  }

  async toggle(): Promise<void> {
    if (this.busy() || !this.desk()) {
      return;
    }
    this.busy.set(true);
    this.error.set(null);
    try {
      if (this.enabled()) {
        await this.trading.stopPumpShorts();
      } else {
        await this.trading.startPumpShorts();
      }
      await this.load();
    } catch {
      this.error.set('Pump Short Bot could not be changed.');
    } finally {
      this.busy.set(false);
    }
  }

  private async load(): Promise<void> {
    const seq = ++this.loadSeq;
    try {
      const desk = await this.trading.pumpShorts();
      if (seq < this.appliedSeq) {
        return;
      }
      this.appliedSeq = seq;
      this.desk.set(desk);
      this.error.set(null);
    } catch {
      if (seq < this.appliedSeq) {
        return;
      }
      this.error.set('Pump Short Bot could not be loaded. The API may be stopped.');
    }
  }
}
