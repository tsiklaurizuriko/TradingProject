import { Component, DestroyRef, computed, inject, input, signal } from '@angular/core';
import { TradingService } from '../../core/trading/trading.service';
import {
  NewsActivityItem,
  NewsDeskDto,
  NewsOrderItem,
  NewsStatsDto,
  knownSum,
  knownSumNote,
  knownSumUsdt,
  pnlClass,
  signedMoney,
} from '../../core/trading/trading.models';
import { startDeskPoll } from '../../shared/desk/desk-poll';

type NewsTab = 'overview' | 'orders' | 'decisions' | 'feed' | 'sources';
type VerdictFilter = 'all' | 'signals' | 'skipped';

const REASONS: Record<string, string> = {
  UNKNOWN_ASSET: 'Not about a listed coin',
  NEWS_TOO_OLD: 'News too old',
  LOW_CONFIDENCE: 'Low confidence',
  LOW_IMPACT: 'Low impact',
  NO_CLEAR_DIRECTION: 'No clear direction',
  AI_DECLINED: 'AI said not to trade',
  UNVERIFIED_SOURCE: 'Unverified source',
  AI_ANALYSIS_FAILED: 'AI analysis failed',
  INVALID_AI_RESPONSE: 'Invalid AI answer',
  LOOKAHEAD: 'Timestamp error',
  ALREADY_PRICED_IN: 'Already priced in',
  MARKET_CONFLICT: 'Market moves against the news',
  INSUFFICIENT_MARKET_DATA: 'Market data missing',
  STALE_MARKET_DATA: 'Market data stale',
  LOW_LIQUIDITY: 'Low liquidity',
  WIDE_SPREAD: 'Spread too wide',
  EXPECTED_EDGE_TOO_SMALL: 'Expected move too small',
  RISK_LIMIT: 'Risk limit',
  EXISTING_POSITION: 'Coin already in a position',
  COOLDOWN: 'Coin in cooldown',
  EVENT_ALREADY_TRADED: 'Event already traded',
  DUPLICATE_EVENT: 'Duplicate story',
  STABLECOIN: 'Stablecoin',
  OTHER: 'Other',
};

@Component({
  selector: 'app-news-page',
  template: `
    @if (!embedded()) {
      <header class="page-header">
        <div>
          <h1>News Trading Bot</h1>
        </div>
        <div class="header-actions">
          @if (desk()) {
            <span class="badge" [class.badge-running]="desk()!.running" [class.badge-stopped]="!desk()!.running">
              {{ desk()!.running ? 'Running' : 'Stopped' }}
            </span>
            <span class="badge" [class.badge-running]="desk()!.mode === 'Live'" [class.badge-stopped]="desk()!.mode !== 'Live'">
              {{ desk()!.mode === 'Live' ? 'Orders' : desk()!.mode }}
            </span>
          }
          <button type="button" class="btn" [class.danger]="desk()?.running" [disabled]="busy() || !desk()" (click)="toggle()">
            {{ desk()?.running ? 'Stop' : 'Start news trading' }}
          </button>
        </div>
      </header>
    }

    @if (error()) {
      <section class="panel">{{ error() }}</section>
    }
    @if (!desk()) {
      @if (!error()) { <section class="panel">Loading news…</section> }
    } @else {
      <nav class="tabs news-nav" role="tablist">
        <button type="button" [class.is-on]="tab() === 'overview'" (click)="tab.set('overview')">Overview</button>
        <button type="button" [class.is-on]="tab() === 'orders'" (click)="tab.set('orders')">
          Orders <span class="count">{{ ordersLoaded() ? orders().length : '—' }}</span>
        </button>
        <button type="button" [class.is-on]="tab() === 'decisions'" (click)="tab.set('decisions')">
          Decisions <span class="count">{{ decisions().length }}</span>
        </button>
        <button type="button" [class.is-on]="tab() === 'feed'" (click)="tab.set('feed')">
          Feed <span class="count">{{ feed().length }}</span>
        </button>
        <button type="button" [class.is-on]="tab() === 'sources'" (click)="tab.set('sources')">
          Sources
          @if (failingSources()) { <span class="count bad">{{ failingSources() }}</span> }
        </button>
      </nav>

      @switch (tab()) {
        @case ('overview') {
          <div class="period">
            <span class="tiny">Period</span>
            <div class="tabs">
              @for (d of [1, 7, 30]; track d) {
                <button type="button" [class.is-on]="days() === d" (click)="setDays(d)">{{ d === 1 ? '24h' : d + ' days' }}</button>
              }
            </div>
          </div>

          <section class="kpis">
            <article class="card kpi">
              <span>Realized PnL</span>
              <strong [class]="pnlClass(stats()?.realizedPnl)">{{ usdt(stats()?.realizedPnl) }}</strong>
              <small>{{ stats() ? stats()!.wins + stats()!.losses : '—' }} closed trades</small>
            </article>
            <article class="card kpi">
              <span>Open PnL</span>
              <strong [class]="pnlClass(openPnl()?.value)" [title]="knownSumNote(openPnl())">{{ knownSumUsdt(openPnl()) }}</strong>
              <small>{{ ordersLoaded() ? openOrders().length : '—' }} open {{ openOrders().length === 1 ? 'position' : 'positions' }}</small>
            </article>
            <article class="card kpi">
              <span>Win rate</span>
              <strong>{{ winRate() }}</strong>
              <small>{{ stats()?.wins ?? '—' }} won · {{ stats()?.losses ?? '—' }} lost</small>
            </article>
            <article class="card kpi">
              <span>Orders sent</span>
              <strong>{{ stats()?.orders ?? '—' }}</strong>
              <small>{{ stats()?.signals ?? '—' }} long or short signals</small>
            </article>
            <article class="card kpi">
              <span>AI analyzed</span>
              <strong>{{ stats()?.analyzedOk ?? '—' }}</strong>
              <small>of {{ stats()?.analyzed ?? '—' }} stories</small>
            </article>
            <article class="card kpi">
              <span>Articles read</span>
              <strong>{{ stats()?.articles ?? '—' }}</strong>
              <small>{{ desk()!.universeCount }} coins watched</small>
            </article>
          </section>

          <div class="overview-grid">
            <section class="panel">
              <div class="section-head"><h2>Why no order</h2><span class="tiny">{{ stats()?.decisions ?? '—' }} decisions</span></div>
              @if (!rejections().length) {
                <p class="tiny">{{ stats() ? 'No decision in this period.' : 'Not loaded yet.' }}</p>
              } @else {
                <ul class="bars">
                  @for (row of rejections(); track row.reason) {
                    <li>
                      <button type="button" class="bar-row" (click)="showReason(row.reason)">
                        <span class="bar-label">{{ reasonLabel(row.reason) }}</span>
                        <span class="bar-track"><span class="bar-fill" [style.width.%]="row.share"></span></span>
                        <span class="bar-value">{{ row.count }}</span>
                      </button>
                    </li>
                  }
                </ul>
              }
            </section>

            <section class="panel">
              <div class="section-head">
                <h2>Latest orders</h2>
                <button type="button" class="link" (click)="tab.set('orders')">All orders</button>
              </div>
              @if (!orders().length) {
                <p class="tiny">{{ ordersLoaded() ? 'No news order yet.' : 'Not loaded yet.' }}</p>
              } @else {
                <ul class="mini-list">
                  @for (row of orders().slice(0, 5); track row.requestedAt + row.coin) {
                    <li>
                      <strong>{{ base(row.coin) }}</strong>
                      <span class="badge" [class.badge-long]="row.side === 'LONG'" [class.badge-short]="row.side === 'SHORT'">{{ sideLabel(row.side) }}</span>
                      <span class="grow tiny">{{ when(row.requestedAt) }}</span>
                      <span [class]="pnlClass(orderPnl(row))">{{ usdt(orderPnl(row)) }}</span>
                    </li>
                  }
                </ul>
              }

              <div class="section-head spaced">
                <h2>Latest decisions</h2>
                <button type="button" class="link" (click)="tab.set('decisions')">All decisions</button>
              </div>
              <ul class="mini-list">
                @for (card of decisions().slice(0, 6); track card.coin + card.at + card.headline) {
                  <li>
                    <strong>{{ base(card.coin) }}</strong>
                    <span class="badge" [class.badge-long]="card.verdict === 'LONG'" [class.badge-short]="card.verdict === 'SHORT'" [class.badge-stopped]="card.verdict === 'NO_TRADE'">
                      {{ verdictLabel(card.verdict) }}
                    </span>
                    <span class="grow ellipsis">{{ card.headline }}</span>
                    <span class="tiny">{{ when(card.at) }}</span>
                  </li>
                }
              </ul>
            </section>
          </div>
        }

        @case ('orders') {
          <section class="kpis three">
            <article class="card kpi">
              <span>Open</span>
              <strong>{{ ordersLoaded() ? openOrders().length : '—' }}</strong>
              <small [class]="pnlClass(openPnl()?.value)" [title]="knownSumNote(openPnl())">{{ knownSumUsdt(openPnl()) }} unrealized</small>
            </article>
            <article class="card kpi">
              <span>Closed</span>
              <strong>{{ ordersLoaded() ? closedOrders().length : '—' }}</strong>
              <small [class]="pnlClass(closedPnl()?.value)" [title]="knownSumNote(closedPnl())">{{ knownSumUsdt(closedPnl()) }} realized</small>
            </article>
            <article class="card kpi">
              <span>Not filled</span>
              <strong>{{ ordersLoaded() ? unfilledOrders().length : '—' }}</strong>
              <small>rejected or not sent by Binance</small>
            </article>
          </section>

          <section class="panel">
            <div class="section-head"><h2>Open positions</h2></div>
            <div class="table-wrap">
              <table class="data-table">
                <thead>
                  <tr>
                    <th>Coin</th><th>Side</th><th class="num">Entry</th><th class="num">Qty</th>
                    <th class="num">Stop</th><th class="num">Target</th><th class="num">PnL</th><th>Opened</th><th>Closes by</th><th>News</th>
                  </tr>
                </thead>
                <tbody>
                  @if (!openOrders().length) {
                    <tr><td colspan="10" class="tiny">{{ ordersLoaded() ? 'No news position is open.' : 'Not loaded yet.' }}</td></tr>
                  }
                  @for (row of openOrders(); track row.requestedAt + row.coin) {
                    <tr>
                      <td><strong>{{ base(row.coin) }}</strong></td>
                      <td><span class="badge" [class.badge-long]="row.side === 'LONG'" [class.badge-short]="row.side === 'SHORT'">{{ sideLabel(row.side) }}</span></td>
                      <td class="num">{{ price(row.entry) }}</td>
                      <td class="num">{{ price(row.quantity) }}</td>
                      <td class="num">{{ price(row.stopLoss) }}</td>
                      <td class="num">{{ price(row.takeProfit) }}</td>
                      <td class="num" [class]="pnlClass(row.unrealizedPnl)">{{ usdt(row.unrealizedPnl) }}</td>
                      <td>{{ when(row.filledAt || row.requestedAt) }}</td>
                      <td>{{ horizonEnd(row) }}</td>
                      <td class="headline-cell">
                        @if (row.url) { <a [href]="row.url" target="_blank" rel="noopener">{{ row.headline }}</a> } @else { {{ row.headline }} }
                      </td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          </section>

          <section class="panel">
            <div class="section-head"><h2>Order history</h2></div>
            <div class="table-wrap">
              <table class="data-table">
                <thead>
                  <tr>
                    <th>Coin</th><th>Side</th><th class="num">Entry</th><th class="num">Qty</th><th class="num">Result</th>
                    <th>Exit</th><th>Opened</th><th>Held</th><th class="num">News to fill</th><th>News</th>
                  </tr>
                </thead>
                <tbody>
                  @if (!historyOrders().length) {
                    <tr><td colspan="10" class="tiny">{{ ordersLoaded() ? 'No news order has closed or been rejected yet.' : 'Not loaded yet.' }}</td></tr>
                  }
                  @for (row of historyOrders(); track row.requestedAt + row.coin) {
                    <tr>
                      <td><strong>{{ base(row.coin) }}</strong></td>
                      <td><span class="badge" [class.badge-long]="row.side === 'LONG'" [class.badge-short]="row.side === 'SHORT'">{{ sideLabel(row.side) }}</span></td>
                      <td class="num">{{ price(row.entry) }}</td>
                      <td class="num">{{ price(row.quantity) }}</td>
                      <td class="num" [class]="pnlClass(row.realizedPnl)">{{ row.filledAt ? usdt(row.realizedPnl) : '—' }}</td>
                      <td><span class="badge" [class]="exitClass(row)">{{ exitLabel(row) }}</span></td>
                      <td>{{ when(row.requestedAt) }}</td>
                      <td>{{ held(row) }}</td>
                      <td class="num">{{ row.newsToFillMs != null ? seconds(row.newsToFillMs) : '—' }}</td>
                      <td class="headline-cell">
                        @if (row.url) { <a [href]="row.url" target="_blank" rel="noopener">{{ row.headline }}</a> } @else { {{ row.headline }} }
                      </td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          </section>
        }

        @case ('decisions') {
          <section class="filters">
            <div class="tabs">
              <button type="button" [class.is-on]="verdict() === 'all'" (click)="verdict.set('all')">All</button>
              <button type="button" [class.is-on]="verdict() === 'signals'" (click)="verdict.set('signals')">Long or short</button>
              <button type="button" [class.is-on]="verdict() === 'skipped'" (click)="verdict.set('skipped')">No order</button>
            </div>
            <input class="coin-search" type="search" placeholder="Filter by coin" [value]="coinFilter()" (input)="coinFilter.set($any($event.target).value)" />
          </section>
          <section class="chips">
            <button type="button" class="chip" [class.is-on]="!reason()" (click)="reason.set(null)">Every reason</button>
            @for (row of decisionReasons(); track row.reason) {
              <button type="button" class="chip" [class.is-on]="reason() === row.reason" (click)="reason.set(row.reason)">
                {{ reasonLabel(row.reason) }} <span>{{ row.count }}</span>
              </button>
            }
          </section>

          @if (!visibleDecisions().length) {
            <section class="panel"><p class="tiny">No decision matches these filters.</p></section>
          } @else {
            <section class="decision-list">
              @for (card of visibleDecisions(); track card.coin + card.at + card.headline) {
                <article class="decision" [class.is-long]="card.verdict === 'LONG'" [class.is-short]="card.verdict === 'SHORT'">
                  <header>
                    <div class="decision-coin">
                      <strong>{{ base(card.coin) }}</strong>
                      <span>{{ card.source }}</span>
                    </div>
                    <span class="badge" [class.badge-long]="card.verdict === 'LONG'" [class.badge-short]="card.verdict === 'SHORT'" [class.badge-stopped]="card.verdict === 'NO_TRADE'">
                      {{ verdictLabel(card.verdict) }}
                    </span>
                    @if (card.reason) {
                      <span class="badge badge-paused">{{ reasonLabel(card.reason) }}</span>
                    }
                    <span class="badge" [class.badge-ok]="sent(card)" [class.badge-error]="card.orderState === 'Rejected'" [class.badge-stopped]="!sent(card) && card.orderState !== 'Rejected'">
                      {{ orderLabel(card.orderState) }}
                    </span>
                    <time>{{ when(card.at) }}</time>
                  </header>
                  @if (card.url) {
                    <a class="headline" [href]="card.url" target="_blank" rel="noopener">{{ card.headline }}</a>
                  } @else {
                    <p class="headline">{{ card.headline }}</p>
                  }
                  <p class="why">{{ card.why }}</p>
                  @if (card.confidence != null || card.impact != null || card.alreadyPricedIn != null) {
                    <div class="scores">
                      @if (card.confidence != null) { <span class="score"><em>Confidence</em><b>{{ card.confidence }}</b><i><u [style.width.%]="card.confidence"></u></i></span> }
                      @if (card.impact != null) { <span class="score"><em>Impact</em><b>{{ card.impact }}</b><i><u [style.width.%]="card.impact"></u></i></span> }
                      @if (card.alreadyPricedIn != null) { <span class="score"><em>Already priced</em><b>{{ card.alreadyPricedIn }}</b><i><u class="warn" [style.width.%]="card.alreadyPricedIn"></u></i></span> }
                    </div>
                  }
                  @if (card.orderLine) {
                    <p class="order-line">{{ card.orderLine }}</p>
                  }
                </article>
              }
            </section>
            @if (filteredDecisions().length > visibleDecisions().length) {
              <button type="button" class="btn more" (click)="pageSize.set(pageSize() + 30)">Show more ({{ filteredDecisions().length - visibleDecisions().length }} left)</button>
            }
          }
        }

        @case ('feed') {
          <section class="panel">
            <div class="section-head"><h2>Latest stories</h2></div>
            <div class="table-wrap">
              <table class="data-table">
                <thead>
                  <tr><th>Time</th><th>Source</th><th>Headline</th><th>Coin</th><th>AI view</th><th class="num">Impact</th><th class="num">Confidence</th></tr>
                </thead>
                <tbody>
                  @if (!feed().length) {
                    <tr><td colspan="7" class="tiny">No story was stored in the last hours.</td></tr>
                  }
                  @for (item of feed(); track item.url + item.publishedAt) {
                    <tr>
                      <td class="nowrap">{{ when(item.publishedAt) }}</td>
                      <td class="nowrap">{{ item.publisher }}</td>
                      <td class="headline-cell">
                        <a [href]="item.url" target="_blank" rel="noopener">{{ item.title }}</a>
                        @if (item.detail) { <div class="tiny">{{ item.detail }}</div> }
                      </td>
                      <td>{{ item.coin ? base(item.coin) : '—' }}</td>
                      <td>{{ item.classification || (item.evaluated ? 'Checked' : 'Waiting') }}</td>
                      <td class="num">{{ pct(item.impact) }}</td>
                      <td class="num">{{ pct(item.confidence) }}</td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          </section>
        }

        @case ('sources') {
          <section class="panel">
            <div class="section-head"><h2>Sources</h2><span class="tiny">{{ desk()!.collectionStatus }}</span></div>
            <div class="table-wrap">
              <table class="data-table">
                <thead>
                  <tr><th>Source</th><th>Status</th><th>Last success</th><th>Next poll</th><th class="num">Fetched</th><th class="num">New</th><th class="num">Duplicates</th><th>Last error</th></tr>
                </thead>
                <tbody>
                  @if (!providers().length) { <tr><td colspan="8" class="tiny">No source has been polled yet.</td></tr> }
                  @for (row of providers(); track row.provider) {
                    <tr>
                      <td><strong>{{ row.provider }}</strong></td>
                      <td class="nowrap">
                        <span class="status-dot" [class.ok]="row.status === 'Working'" [class.warn]="row.status === 'Waiting' || row.status === 'Pending'" [class.bad]="row.status === 'Failing' || row.status === 'Disabled'"></span>
                        {{ row.status }}
                      </td>
                      <td class="nowrap">{{ row.lastSuccessUtc ? when(row.lastSuccessUtc) : '—' }}</td>
                      <td class="nowrap">{{ row.nextEligibleUtc ? when(row.nextEligibleUtc) : '—' }}</td>
                      <td class="num">{{ row.fetched }}</td>
                      <td class="num">{{ row.inserted }}</td>
                      <td class="num">{{ row.deduplicated }}</td>
                      <td class="tiny">{{ row.status === 'Failing' || row.status === 'Disabled' ? row.lastError : '' }}</td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          </section>
        }
      }
    }
  `,
  styles: `
    .header-actions { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
    .news-nav { width: fit-content; max-width: 100%; overflow-x: auto; margin: 14px 0; }
    .news-nav .count { margin-left: 6px; padding: 1px 7px; border-radius: 999px; background: var(--bg-secondary); font-size: 11px; color: var(--text-secondary); }
    .news-nav .count.bad { background: var(--danger-soft); color: #ff9aaa; }
    .tiny { color: var(--text-secondary); font-size: 12px; }
    .period { display: flex; align-items: center; gap: 10px; margin-bottom: 12px; }
    .period .tabs { width: fit-content; }
    .kpis { display: grid; grid-template-columns: repeat(6, minmax(0, 1fr)); gap: 12px; margin-bottom: 14px; }
    .kpis.three { grid-template-columns: repeat(3, minmax(0, 1fr)); }
    .kpi { display: grid; gap: 4px; }
    .kpi span, .kpi small { color: var(--text-secondary); font-size: 12px; }
    .kpi strong { font-size: 22px; font-variant-numeric: tabular-nums; }
    .overview-grid { display: grid; grid-template-columns: minmax(0, 1fr) minmax(0, 1fr); gap: 12px; }
    .section-head { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; margin-bottom: 10px; }
    .section-head h2 { margin: 0; margin-right: auto; }
    .section-head.spaced { margin-top: 18px; }
    .link { background: none; border: 0; color: var(--accent, #7aa2ff); cursor: pointer; font-size: 12px; padding: 0; }
    .bars { list-style: none; margin: 0; padding: 0; display: grid; gap: 6px; }
    .bar-row { width: 100%; display: grid; grid-template-columns: 190px 1fr 56px; align-items: center; gap: 10px; background: none; border: 0; color: inherit; padding: 4px 0; cursor: pointer; text-align: left; font-size: 13px; }
    .bar-row:hover .bar-label { text-decoration: underline; }
    .bar-track { height: 8px; border-radius: 999px; background: var(--bg-secondary); overflow: hidden; }
    .bar-fill { display: block; height: 100%; border-radius: 999px; background: linear-gradient(90deg, #5b7cfa, #8f6bff); }
    .bar-value { text-align: right; font-variant-numeric: tabular-nums; color: var(--text-secondary); }
    .mini-list { list-style: none; margin: 0; padding: 0; display: grid; gap: 8px; }
    .mini-list li { display: flex; align-items: center; gap: 8px; font-size: 13px; min-width: 0; }
    .grow { flex: 1; min-width: 0; }
    .ellipsis { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
    .nowrap { white-space: nowrap; }
    .headline-cell { min-width: 260px; max-width: 460px; }
    .headline-cell a { color: inherit; text-decoration: none; }
    .headline-cell a:hover { text-decoration: underline; }
    .filters { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; margin-bottom: 10px; }
    .filters .tabs { width: fit-content; }
    .coin-search { height: 34px; padding: 0 12px; border-radius: 8px; border: 1px solid var(--border); background: var(--bg-card); color: inherit; min-width: 200px; }
    .chips { display: flex; gap: 6px; flex-wrap: wrap; margin-bottom: 12px; }
    .chip { border: 1px solid var(--border); background: var(--bg-card); color: var(--text-secondary); border-radius: 999px; padding: 4px 10px; font-size: 12px; cursor: pointer; }
    .chip span { margin-left: 4px; opacity: .7; }
    .chip.is-on { color: var(--text-primary); border-color: #5b7cfa; background: rgba(91, 124, 250, .14); }
    .decision-list { display: grid; gap: 10px; margin-bottom: 12px; }
    .decision { background: var(--bg-card); border: 1px solid var(--border); border-left: 3px solid var(--border); border-radius: var(--radius); padding: 14px 16px; display: grid; gap: 8px; }
    .decision.is-long { border-left-color: var(--success); }
    .decision.is-short { border-left-color: var(--danger); }
    .decision header { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
    .decision-coin { display: flex; align-items: baseline; gap: 8px; margin-right: auto; }
    .decision-coin strong { font-size: 16px; }
    .decision-coin span, .decision time { color: var(--text-secondary); font-size: 12px; }
    .headline { margin: 0; font-size: 14px; font-weight: 650; color: inherit; }
    a.headline { text-decoration: none; }
    a.headline:hover { text-decoration: underline; }
    .why { margin: 0; font-size: 14px; line-height: 1.45; }
    .scores { display: flex; gap: 18px; flex-wrap: wrap; }
    .score { display: grid; grid-template-columns: auto auto; column-gap: 8px; row-gap: 3px; align-items: baseline; font-size: 12px; min-width: 130px; }
    .score em { font-style: normal; color: var(--text-secondary); }
    .score b { text-align: right; font-variant-numeric: tabular-nums; }
    .score i { grid-column: 1 / -1; height: 4px; border-radius: 999px; background: var(--bg-secondary); overflow: hidden; }
    .score u { display: block; height: 100%; background: #5b7cfa; text-decoration: none; }
    .score u.warn { background: var(--warning); }
    .order-line { margin: 0; padding: 8px 10px; border-radius: 8px; background: var(--bg-secondary); font-size: 13px; }
    .more { display: block; margin: 0 auto 12px; }
    .panel { margin-bottom: 12px; }
    .table-wrap { overflow-x: auto; }
    @media (max-width: 1200px) { .kpis { grid-template-columns: repeat(3, minmax(0, 1fr)); } }
    @media (max-width: 900px) { .overview-grid { grid-template-columns: 1fr; } .bar-row { grid-template-columns: 140px 1fr 44px; } }
    @media (max-width: 640px) { .kpis, .kpis.three { grid-template-columns: repeat(2, minmax(0, 1fr)); } }
  `,
})
export class NewsPage {
  readonly embedded = input(false);
  private readonly trading = inject(TradingService);
  readonly desk = signal<NewsDeskDto | null>(null);
  readonly stats = signal<NewsStatsDto | null>(null);
  readonly orders = signal<NewsOrderItem[]>([]);
  readonly ordersLoaded = signal(false);
  readonly busy = signal(false);
  private loadSeq = 0;
  private appliedSeq = 0;
  readonly activity = signal<NewsActivityItem[] | null>(null);
  readonly error = signal<string | null>(null);
  readonly tab = signal<NewsTab>('overview');
  readonly days = signal(7);
  readonly verdict = signal<VerdictFilter>('all');
  readonly reason = signal<string | null>(null);
  readonly coinFilter = signal('');
  readonly pageSize = signal(30);
  readonly pnlClass = pnlClass;
  readonly knownSumNote = knownSumNote;
  readonly knownSumUsdt = knownSumUsdt;

  readonly decisions = computed(() => this.activity() ?? this.desk()?.activity ?? []);
  readonly feed = computed(() => this.desk()?.items ?? []);
  readonly providers = computed(() => this.desk()?.providers ?? []);
  readonly failingSources = computed(() => this.providers().filter(row => row.status === 'Failing').length);
  readonly openOrders = computed(() => this.orders().filter(row => row.filledAt && !row.closedAt));
  readonly closedOrders = computed(() => this.orders().filter(row => row.filledAt && row.closedAt));
  readonly unfilledOrders = computed(() => this.orders().filter(row => !row.filledAt));
  readonly historyOrders = computed(() => this.orders().filter(row => !row.filledAt || row.closedAt));
  readonly openPnl = computed(() => this.ordersLoaded() ? knownSum(this.openOrders().map(row => row.unrealizedPnl)) : null);
  readonly closedPnl = computed(() => this.ordersLoaded() ? knownSum(this.closedOrders().map(row => row.realizedPnl)) : null);

  readonly rejections = computed(() => {
    const rows = this.stats()?.rejections ?? [];
    const top = Math.max(1, ...rows.map(row => row.count));
    return rows.map(row => ({ ...row, share: (row.count / top) * 100 }));
  });

  readonly decisionReasons = computed(() => {
    const counts = new Map<string, number>();
    for (const card of this.decisions()) {
      if (card.reason) {
        counts.set(card.reason, (counts.get(card.reason) ?? 0) + 1);
      }
    }
    return [...counts.entries()].map(([reason, count]) => ({ reason, count })).sort((a, b) => b.count - a.count);
  });

  readonly filteredDecisions = computed(() => {
    const verdict = this.verdict();
    const reason = this.reason();
    const coin = this.coinFilter().trim().toUpperCase();
    return this.decisions().filter(card => {
      if (verdict === 'signals' && card.verdict === 'NO_TRADE') return false;
      if (verdict === 'skipped' && card.verdict !== 'NO_TRADE') return false;
      if (reason && card.reason !== reason) return false;
      if (coin && !card.coin.toUpperCase().includes(coin)) return false;
      return true;
    });
  });

  readonly visibleDecisions = computed(() => this.filteredDecisions().slice(0, this.pageSize()));

  constructor() {
    startDeskPoll(inject(DestroyRef), () => this.load(), this.trading.desksChanged);
  }

  setDays(days: number): void {
    this.days.set(days);
    this.stats.set(null);
    void this.loadStats();
  }

  showReason(reason: string): void {
    this.reason.set(reason);
    this.verdict.set('skipped');
    this.pageSize.set(30);
    this.tab.set('decisions');
  }

  winRate(): string {
    const wins = this.stats()?.wins ?? 0;
    const total = wins + (this.stats()?.losses ?? 0);
    return total ? `${Math.round((wins / total) * 100)}%` : '—';
  }

  orderPnl(row: NewsOrderItem): number | null {
    return row.closedAt ? row.realizedPnl : row.unrealizedPnl;
  }

  usdt(value: number | null | undefined): string {
    return value == null ? '—' : `${signedMoney(value)} USDT`;
  }

  pct(value: number | null): string {
    if (value == null || value <= 0) return '—';
    return String(Math.round(value <= 1 ? value * 100 : value));
  }

  price(value: number | null | undefined): string {
    if (value == null || Number.isNaN(value) || value === 0) {
      return '—';
    }
    const digits = value >= 100 ? 2 : value >= 1 ? 4 : 6;
    return value.toLocaleString(undefined, { maximumFractionDigits: digits });
  }

  sent(card: NewsActivityItem): boolean {
    return card.orderState === 'Sent' || card.orderState === 'Filled' || card.orderState === 'Closed';
  }

  base(coin: string): string {
    return coin.replace(/(USDT|USDC)$/i, '') || 'News';
  }

  sideLabel(side: string): string {
    return side === 'SHORT' ? 'Short' : side === 'LONG' ? 'Long' : side;
  }

  verdictLabel(verdict: string): string {
    return verdict === 'LONG' ? 'Long' : verdict === 'SHORT' ? 'Short' : 'No trade';
  }

  reasonLabel(code: string): string {
    return REASONS[code] ?? code.replace(/_/g, ' ').toLowerCase().replace(/^\w/, c => c.toUpperCase());
  }

  orderLabel(state: string): string {
    switch (state) {
      case 'Filled': return 'Order filled';
      case 'Sent': return 'Order sent';
      case 'Closed': return 'Position closed';
      case 'Rejected': return 'Risk rejected';
      default: return 'No order';
    }
  }

  exitLabel(row: NewsOrderItem): string {
    if (!row.filledAt) {
      return row.status === 'NOT_SENT' ? 'Not sent' : 'Not filled';
    }
    switch (row.exitReason) {
      case 'stop': return 'Stop loss';
      case 'take': return 'Take profit';
      case 'horizon': return 'Time exit';
      case 'manual': return 'Closed by hand';
      default: return 'Closed';
    }
  }

  exitClass(row: NewsOrderItem): string {
    if (!row.filledAt || row.exitReason === 'stop') return 'badge badge-error';
    if (row.exitReason === 'take') return 'badge badge-ok';
    return 'badge badge-stopped';
  }

  horizonEnd(row: NewsOrderItem): string {
    const start = row.filledAt || row.requestedAt;
    if (!row.horizonMinutes) return '—';
    return this.when(new Date(new Date(start).getTime() + row.horizonMinutes * 60000).toISOString());
  }

  held(row: NewsOrderItem): string {
    if (!row.filledAt || !row.closedAt) return '—';
    const minutes = Math.max(0, Math.round((new Date(row.closedAt).getTime() - new Date(row.filledAt).getTime()) / 60000));
    if (minutes < 60) return `${minutes}m`;
    const hours = Math.floor(minutes / 60);
    return hours < 48 ? `${hours}h ${minutes % 60}m` : `${Math.floor(hours / 24)}d ${hours % 24}h`;
  }

  seconds(ms: number): string {
    return ms < 60000 ? `${(ms / 1000).toFixed(1)}s` : `${Math.round(ms / 60000)}m`;
  }

  when(value: string): string {
    const date = new Date(value);
    if (Number.isNaN(date.getTime())) {
      return value;
    }
    return date.toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' });
  }

  async toggle(): Promise<void> {
    if (this.busy() || !this.desk()) {
      return;
    }
    this.busy.set(true);
    this.error.set(null);
    try {
      if (this.desk()?.running) {
        await this.trading.stopNewsTrading();
      } else {
        await this.trading.startNewsTrading();
      }
      await this.load();
    } catch {
      this.error.set('News trading could not be changed. Restart the API so the database migration is applied.');
    } finally {
      this.busy.set(false);
    }
  }

  private async load(): Promise<void> {
    const seq = ++this.loadSeq;
    try {
      const desk = await this.trading.newsDesk();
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
      this.error.set('News status could not be loaded. The API may be stopped, or the news tables are not migrated yet.');
      return;
    }
    await Promise.all([this.loadStats(), this.loadOrders(), this.loadActivity()]);
  }

  private async loadStats(): Promise<void> {
    const days = this.days();
    try {
      const stats = await this.trading.newsStats(days);
      if (days === this.days()) {
        this.stats.set(stats);
      }
    } catch {
      // Keep the last known figures of this period.
    }
  }

  private async loadOrders(): Promise<void> {
    try {
      this.orders.set(await this.trading.newsOrders());
      this.ordersLoaded.set(true);
    } catch {
      // Keep the last known orders.
    }
  }

  private async loadActivity(): Promise<void> {
    try {
      this.activity.set(await this.trading.newsActivity(300));
    } catch {
      // Keep the last known decisions.
    }
  }
}
