import { Component, DestroyRef, computed, inject, input, output, signal } from '@angular/core';
import { TradingService } from '../../core/trading/trading.service';
import {
  FundingTakeDesk,
  NewsDeskDto,
  NewsOrderItem,
  UnexplainedPumpDesk,
  fundingDeskFigures,
  hasBotId,
  isExternalPosition,
  knownSumNote,
  knownSumText,
  newsDeskFigures,
  pumpDeskFigures,
  botBookResult,
  pnlClass,
  signedMoney,
} from '../../core/trading/trading.models';
import { ToastService } from '../../core/ui/toast.service';
import { startDeskPoll } from '../../shared/desk/desk-poll';

export type DeskId = 'strategy' | 'news' | 'pump' | 'funding';

export function parseDesk(value: string | null | undefined): DeskId {
  return value === 'news' || value === 'pump' || value === 'funding' ? value : 'strategy';
}

@Component({
  selector: 'app-desk-board',
  template: `
    <section class="desk-board" aria-label="Trading desks">
      <article class="card desk-card desk-link" [class.is-on]="desk() === 'strategy'" role="button" tabindex="0" (click)="pick.emit('strategy')" (keydown.enter)="pickByKey($event, 'strategy')" (keydown.space)="pickByKey($event, 'strategy')">
        <div class="desk-card-head">
          <strong>Chart Strategy Bot</strong>
          <span class="desk-card-meta">
            <span class="badge" [class.badge-running]="runningBots() > 0" [class.badge-stopped]="runningBots() === 0">
              {{ overviewLoaded() ? runningBots() + ' running' : trading.restOk() === false ? 'Unknown' : 'Loading…' }}
            </span>
            <span class="desk-go" aria-hidden="true">›</span>
          </span>
        </div>
        <div class="desk-stats">
          <div><span>Bots</span><strong>{{ overviewLoaded() ? bots() : '—' }}</strong></div>
          <div><span>Open</span><strong>{{ overviewLoaded() ? strategyOpen() : '—' }}</strong></div>
          <div><span>Closed</span><strong>{{ botBook()?.closed ?? '—' }}</strong></div>
          <div><span>Result</span><strong [class]="pnlClass(botBook()?.total)">{{ botBook() ? signedMoney(botBook()!.total) : '—' }}</strong></div>
        </div>
      </article>

      <article class="card desk-card desk-link" [class.is-on]="desk() === 'news'" role="button" tabindex="0" (click)="pick.emit('news')" (keydown.enter)="pickByKey($event, 'news')" (keydown.space)="pickByKey($event, 'news')">
        <div class="desk-card-head">
          <strong>News Trading Bot</strong>
          <span class="desk-card-meta">
            <span class="badge" [class.badge-running]="news()?.running" [class.badge-stopped]="!news()?.running">
              {{ badge(news()?.running, 'Running') }}
            </span>
            <span class="desk-go" aria-hidden="true">›</span>
          </span>
        </div>
        <div class="desk-stats">
          <div><span>Open</span><strong>{{ newsFigures()?.open ?? '—' }}</strong></div>
          <div><span>Open PnL</span><strong [class]="pnlClass(newsFigures()?.openPnl?.value)" [title]="knownSumNote(newsFigures()?.openPnl)">{{ knownSumText(newsFigures()?.openPnl) }}</strong></div>
          <div><span>Closed</span><strong>{{ newsFigures()?.closed ?? '—' }}</strong></div>
          <div><span>Result</span><strong [class]="pnlClass(newsFigures()?.result?.value)" [title]="knownSumNote(newsFigures()?.result)">{{ knownSumText(newsFigures()?.result) }}</strong></div>
        </div>
        <div class="desk-card-actions" (click)="$event.stopPropagation()">
          <button type="button" class="btn sm" [class.danger]="news()?.running" [class.accent]="!news()?.running" [disabled]="busy().has('news') || !news()" (click)="toggleNews()">
            {{ news()?.running ? 'Stop' : 'Start' }}
          </button>
        </div>
      </article>

      <article class="card desk-card desk-link" [class.is-on]="desk() === 'pump'" role="button" tabindex="0" (click)="pick.emit('pump')" (keydown.enter)="pickByKey($event, 'pump')" (keydown.space)="pickByKey($event, 'pump')">
        <div class="desk-card-head">
          <strong>Pump Short Bot</strong>
          <span class="desk-card-meta">
            <span class="badge" [class.badge-running]="pump()?.enabled" [class.badge-stopped]="!pump()?.enabled">
              {{ badge(pump()?.enabled, 'Scanning') }}
            </span>
            <span class="desk-go" aria-hidden="true">›</span>
          </span>
        </div>
        <div class="desk-stats">
          <div><span>Open</span><strong>{{ pumpFigures()?.open ?? '—' }}</strong></div>
          <div><span>Waiting</span><strong>{{ pumpFigures()?.waiting ?? '—' }}</strong></div>
          <div><span>Closed</span><strong>{{ pumpFigures()?.closed ?? '—' }}</strong></div>
          <div><span>Result</span><strong [class]="pnlClass(pumpFigures()?.result?.value)" [title]="knownSumNote(pumpFigures()?.result)">{{ knownSumText(pumpFigures()?.result) }}</strong></div>
        </div>
        <div class="desk-card-actions" (click)="$event.stopPropagation()">
          <button type="button" class="btn sm" [class.danger]="pump()?.enabled" [class.accent]="!pump()?.enabled" [disabled]="busy().has('pump') || !pump()" (click)="togglePump()">
            {{ pump()?.enabled ? 'Stop' : 'Start' }}
          </button>
        </div>
      </article>

      <article class="card desk-card desk-link" [class.is-on]="desk() === 'funding'" role="button" tabindex="0" (click)="pick.emit('funding')" (keydown.enter)="pickByKey($event, 'funding')" (keydown.space)="pickByKey($event, 'funding')">
        <div class="desk-card-head">
          <strong>Collect Funding Bot</strong>
          <span class="desk-card-meta">
            <span class="badge" [class.badge-running]="funding()?.enabled" [class.badge-stopped]="!funding()?.enabled">
              {{ badge(funding()?.enabled, 'Scanning') }}
            </span>
            <span class="desk-go" aria-hidden="true">›</span>
          </span>
        </div>
        <div class="desk-stats">
          <div><span>Open</span><strong>{{ fundingFigures()?.open ?? '—' }}</strong></div>
          <div><span>Waiting</span><strong>{{ fundingFigures()?.waiting ?? '—' }}</strong></div>
          <div><span>Closed</span><strong>{{ fundingFigures()?.closed ?? '—' }}</strong></div>
          <div><span>Result</span><strong [class]="pnlClass(fundingFigures()?.result?.value)" [title]="knownSumNote(fundingFigures()?.result)">{{ knownSumText(fundingFigures()?.result) }}</strong></div>
        </div>
        <div class="desk-card-actions" (click)="$event.stopPropagation()">
          <button type="button" class="btn sm" [class.danger]="funding()?.enabled" [class.accent]="!funding()?.enabled" [disabled]="busy().has('funding') || !funding()" (click)="toggleFunding()">
            {{ funding()?.enabled ? 'Stop' : 'Start' }}
          </button>
        </div>
      </article>
    </section>
  `,
  styles: `
    .desk-board {
      display: grid;
      grid-template-columns: repeat(4, minmax(0, 1fr));
      gap: 12px;
    }
    .desk-card {
      display: grid;
      gap: 12px;
      align-content: start;
    }
    .desk-card.is-on {
      border-color: rgba(22, 119, 255, 0.7);
      box-shadow: 0 0 0 1px rgba(22, 119, 255, 0.28);
    }
    .desk-link {
      cursor: pointer;
      transition: border-color 0.15s ease, background 0.15s ease, transform 0.15s ease;
    }
    .desk-link:hover,
    .desk-link:focus-visible {
      border-color: rgba(22, 119, 255, 0.7);
      background: var(--bg-hover);
      transform: translateY(-1px);
    }
    .desk-card-head {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 8px;
    }
    .desk-card-head > strong {
      min-width: 0;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }
    .desk-card-meta {
      display: inline-flex;
      align-items: center;
      gap: 8px;
      flex-shrink: 0;
      white-space: nowrap;
    }
    .desk-go {
      color: var(--muted);
      font-size: 18px;
      line-height: 1;
    }
    .desk-link:hover .desk-go,
    .desk-link:focus-visible .desk-go {
      color: var(--text-primary);
    }
    .desk-stats {
      display: grid;
      grid-template-columns: 1fr 1fr;
      gap: 8px 12px;
    }
    .desk-stats span {
      display: block;
      color: var(--text-secondary);
      font-size: 11px;
    }
    .desk-stats strong {
      display: block;
      margin-top: 2px;
      font-size: 14px;
    }
    .desk-card-actions {
      display: flex;
      gap: 8px;
      flex-wrap: wrap;
    }
    @media (max-width: 1360px) {
      .desk-board { grid-template-columns: repeat(2, minmax(0, 1fr)); }
    }
    @media (max-width: 640px) {
      .desk-board { grid-template-columns: 1fr; }
    }
  `,
})
export class DeskBoardComponent {
  readonly desk = input<DeskId>('strategy');
  readonly pick = output<DeskId>();
  readonly trading = inject(TradingService);
  private readonly toast = inject(ToastService);
  /** Null until the first successful load. A later failure keeps the last known values. */
  readonly news = signal<NewsDeskDto | null>(null);
  readonly newsOrders = signal<NewsOrderItem[] | null>(null);
  readonly pump = signal<UnexplainedPumpDesk | null>(null);
  readonly funding = signal<FundingTakeDesk | null>(null);
  private readonly tried = signal(false);
  private loadSeq = 0;
  private appliedSeq = 0;
  readonly busy = signal<ReadonlySet<DeskId>>(new Set());
  readonly newsFigures = computed(() => newsDeskFigures(this.newsOrders()));
  readonly pumpFigures = computed(() => pumpDeskFigures(this.pump()));
  readonly fundingFigures = computed(() => fundingDeskFigures(this.funding()));
  readonly knownSumText = knownSumText;
  readonly knownSumNote = knownSumNote;
  readonly overviewLoaded = computed(() => this.trading.overview() !== null);
  readonly bots = computed(() => this.trading.workspaceBots().length);
  readonly runningBots = computed(() => this.trading.runningWorkspaceBots().length);
  readonly pnlClass = pnlClass;
  readonly signedMoney = signedMoney;
  botBook() {
    const snap = this.trading.performance();
    return snap && snap.mode === 'Live' ? botBookResult(snap.strategyResults) : null;
  }
  strategyOpen(): number {
    return this.trading.workspacePositions().filter((row) => (row.quantity ?? 0) > 0 && hasBotId(row.botId) && !isExternalPosition(row)).length;
  }

  constructor() {
    startDeskPoll(inject(DestroyRef), () => this.load(), this.trading.desksChanged);
  }

  badge(on: boolean | undefined, onLabel: string): string {
    if (on === undefined) {
      return this.tried() ? 'Unknown' : 'Loading…';
    }
    return on ? onLabel : 'Stopped';
  }

  /** Enter on the nested Start/Stop button bubbles here too; only a key on the card itself picks the desk. */
  pickByKey(event: Event, desk: DeskId): void {
    if (event.target !== event.currentTarget) {
      return;
    }
    event.preventDefault();
    this.pick.emit(desk);
  }

  async toggleNews(): Promise<void> {
    await this.run('news', this.news()?.running ? () => this.trading.stopNewsTrading() : () => this.trading.startNewsTrading(), 'News Trading Bot');
  }

  async togglePump(): Promise<void> {
    await this.run('pump', this.pump()?.enabled ? () => this.trading.stopPumpShorts() : () => this.trading.startPumpShorts(), 'Pump Short Bot');
  }

  async toggleFunding(): Promise<void> {
    await this.run('funding', this.funding()?.enabled ? () => this.trading.stopFundingTake() : () => this.trading.startFundingTake(), 'Collect Funding Bot');
  }

  private async run(desk: DeskId, action: () => Promise<unknown>, label: string): Promise<void> {
    if (this.busy().has(desk)) {
      return;
    }
    this.busy.update((current) => new Set(current).add(desk));
    try {
      await action();
      await this.load();
    } catch {
      this.toast.show(label, `${label} could not be changed.`, 'error');
    } finally {
      this.busy.update((current) => new Set([...current].filter((item) => item !== desk)));
    }
  }

  private async load(): Promise<void> {
    const seq = ++this.loadSeq;
    const [news, orders, pump, funding] = await Promise.allSettled([
      this.trading.newsDesk(),
      this.trading.newsOrders(),
      this.trading.pumpShorts(),
      this.trading.fundingTake(),
    ]);
    // A slow older poll must not overwrite a newer answer.
    if (seq < this.appliedSeq) {
      return;
    }
    this.appliedSeq = seq;
    this.tried.set(true);
    if (news.status === 'fulfilled') {
      this.news.set(news.value);
    }
    if (orders.status === 'fulfilled') {
      this.newsOrders.set(orders.value);
    }
    if (pump.status === 'fulfilled') {
      this.pump.set(pump.value);
    }
    if (funding.status === 'fulfilled') {
      this.funding.set(funding.value);
    }
  }
}
