import { Component, DestroyRef, EventEmitter, Output, computed, inject, signal } from '@angular/core';
import { AuthService } from '../../core/auth/auth.service';
import { TradingService } from '../../core/trading/trading.service';
import { ToastService } from '../../core/ui/toast.service';
import { UiStateService } from '../../core/ui/ui-state.service';
import { startDeskPoll } from '../desk/desk-poll';
import { ConfirmModalComponent } from '../ui/ui-kit';

@Component({
  selector: 'app-emergency-stop',
  imports: [ConfirmModalComponent],
  template: `
    @if (auth.isOperator() && (hasRunning() || hasPositions())) {
      <div>
        @if (hasPositions()) {
          <button class="emergency-fab" type="button" [disabled]="busy()" (click)="flattenOpen.set(true)" aria-label="Close all positions" title="Close all positions">
            ⛔ <span class="emergency-fab-label">Close All Positions</span>
          </button>
        }
        @if (hasRunning()) {
          <button class="emergency-fab" type="button" [disabled]="busy()" (click)="open.set(true)" aria-label="Emergency stop" title="Emergency stop">
            🛑 <span class="emergency-fab-label">Emergency Stop</span>
          </button>
        }
      </div>
    }
    <app-confirm-modal
      [open]="open()"
      title="Emergency Stop"
      [message]="'This stops Chart Strategy Bot, News Trading Bot, Pump Short Bot, and Collect Funding Bot. It does not place a new order. Open positions keep their stop-loss and take-profit on Binance.'"
      [warning]="'New entries stop. Open positions stay on Binance with their existing stops.'"
      confirmLabel="Emergency Stop"
      [danger]="true"
      (cancel)="open.set(false)"
      (confirm)="run()"
    />
    <app-confirm-modal
      [open]="flattenOpen()"
      title="Close All Positions"
      [message]="'This stops every desk, cancels stop-loss and take-profit orders, and closes every open Binance futures position with a reduce-only market order.'"
      warning="Real orders are sent to Binance at market price."
      confirmLabel="Close All Positions"
      [danger]="true"
      (cancel)="flattenOpen.set(false)"
      (confirm)="flatten()"
    />
  `,
})
export class EmergencyStopComponent {
  private readonly trading = inject(TradingService);
  private readonly toast = inject(ToastService);
  readonly auth = inject(AuthService);
  readonly ui = inject(UiStateService);
  readonly open = signal(false);
  readonly flattenOpen = signal(false);
  /** Last known state. Null after a try means unknown, which counts as running: a failed request must not hide the button. */
  readonly newsRunning = signal<boolean | null>(null);
  readonly pumpRunning = signal<boolean | null>(null);
  readonly fundingRunning = signal<boolean | null>(null);
  private readonly desksTried = signal(false);
  readonly busy = signal(false);
  /** The first overview request failed, so running bots and open positions are not known. */
  private readonly overviewUnknown = computed(() => this.trading.overview() === null && this.trading.restOk() === false);
  readonly hasRunning = computed(() =>
    this.overviewUnknown() ||
    this.trading.runningWorkspaceBots().length > 0 ||
    [this.newsRunning(), this.pumpRunning(), this.fundingRunning()].some((running) => running ?? this.desksTried()),
  );
  readonly hasPositions = computed(() => this.overviewUnknown() || this.trading.positions().length > 0);
  private loadSeq = 0;
  private appliedSeq = 0;
  @Output() stopped = new EventEmitter<void>();

  constructor() {
    startDeskPoll(inject(DestroyRef), () => this.loadDesks(), this.trading.desksChanged);
  }

  async run(): Promise<void> {
    this.open.set(false);
    if (this.busy()) {
      return;
    }
    this.busy.set(true);
    try {
      await this.trading.emergencyStop();
      await this.trading.refresh();
      await this.loadDesks();
      this.toast.show('Emergency stop', 'Chart Strategy Bot, News Trading Bot, Pump Short Bot, and Collect Funding Bot were stopped. Positions were left open.', 'success');
      this.stopped.emit();
    } catch {
      this.toast.show('Emergency stop failed', 'Could not reach the API.', 'error');
    } finally {
      this.busy.set(false);
    }
  }

  async flatten(): Promise<void> {
    this.flattenOpen.set(false);
    if (this.busy()) {
      return;
    }
    this.busy.set(true);
    try {
      const report = await this.trading.flattenAll();
      await this.trading.refresh();
      await this.loadDesks();
      if (report.flat) {
        this.toast.show('All positions closed', `Binance reports no open position. ${report.botsStopped} bots stopped.`, 'success');
      } else {
        const left = report.remaining.length ? `Still open: ${report.remaining.join(', ')}.` : '';
        this.toast.show('Close all needs attention', `${left} ${report.failures.join(' ')}`.trim(), 'error');
      }
      this.stopped.emit();
    } catch {
      this.toast.show('Close all failed', 'Could not reach the API. Check Binance directly.', 'error');
    } finally {
      this.busy.set(false);
    }
  }

  private async loadDesks(): Promise<void> {
    const seq = ++this.loadSeq;
    const [news, pump, funding] = await Promise.allSettled([
      this.trading.newsDesk(),
      this.trading.pumpShorts(),
      this.trading.fundingTake(),
    ]);
    if (seq < this.appliedSeq) {
      return;
    }
    this.appliedSeq = seq;
    if (news.status === 'fulfilled') {
      this.newsRunning.set(news.value.running);
    }
    if (pump.status === 'fulfilled') {
      this.pumpRunning.set(pump.value.enabled);
    }
    if (funding.status === 'fulfilled') {
      this.fundingRunning.set(funding.value.enabled);
    }
    this.desksTried.set(true);
  }
}
