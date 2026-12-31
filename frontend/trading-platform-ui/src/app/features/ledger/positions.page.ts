import { Component, computed, inject, signal } from '@angular/core';
import { TradingService } from '../../core/trading/trading.service';
import {
  PositionDto,
  groupPositionsByStrategy,
  isolatedRoi,
  money,
  modeBadge,
  notionalUsdt,
  pnlClass,
  price,
  qty,
  signedMoney,
} from '../../core/trading/trading.models';
import { ToastService } from '../../core/ui/toast.service';
import { UiStateService } from '../../core/ui/ui-state.service';
import { ListQuery, timeValue } from '../../shared/lists/list-query';
import { SortBtnComponent } from '../../shared/lists/list-tools';
import { IconComponent } from '../../shared/icon/icon';
import { ConfirmModalComponent, EmptyStateComponent } from '../../shared/ui/ui-kit';

@Component({
  selector: 'app-positions-page',
  imports: [EmptyStateComponent, SortBtnComponent, ConfirmModalComponent, IconComponent],
  template: `
    @if (trading.workspacePositions().length === 0) {
      <section class="panel">
        <app-empty-state [title]="trading.overview() ? 'No active positions' : trading.restOk() === false ? 'Positions could not be loaded' : 'Loading positions…'" actionLabel="View Market" actionLink="/trading" />
      </section>
    } @else {
      <div style="display:grid;gap:12px">
        @for (group of groups(); track group.key) {
          <section class="panel" [class.is-collapsed]="ui.isCollapsed(groupKey(group.key))">
            <div class="section-head">
              <button type="button" class="section-fold" (click)="ui.toggleCollapsed(groupKey(group.key))" [attr.aria-expanded]="!ui.isCollapsed(groupKey(group.key))">
                <app-icon name="chevron" [class.is-closed]="ui.isCollapsed(groupKey(group.key))" />
                <h2>{{ group.name }} ({{ group.rows.length }})</h2>
              </button>
              <div class="section-head-meta">
                <span class="tiny">{{ money(group.notional) }} notional</span>
                <span class="tiny" [class]="pnlClass(group.pnl)">{{ signedMoney(group.pnl) }}</span>
              </div>
            </div>
            @if (!ui.isCollapsed(groupKey(group.key))) {
              <table class="data-table">
                <thead>
                  <tr>
                    <th><app-sort-btn column="symbol" [query]="list">Coin</app-sort-btn></th>
                    <th><app-sort-btn column="side" [query]="list">Side</app-sort-btn></th>
                    <th class="num"><app-sort-btn column="entry" [query]="list" align="end">Entry</app-sort-btn></th>
                    <th class="num"><app-sort-btn column="mark" [query]="list" align="end">Mark</app-sort-btn></th>
                    <th class="num"><app-sort-btn column="qty" [query]="list" align="end">Qty</app-sort-btn></th>
                    <th class="num"><app-sort-btn column="size" [query]="list" align="end">Notional</app-sort-btn></th>
                    <th class="num"><app-sort-btn column="risk" [query]="list" align="end">Planned Risk</app-sort-btn></th>
                    <th class="num"><app-sort-btn column="margin" [query]="list" align="end">Margin</app-sort-btn></th>
                    <th class="num"><app-sort-btn column="lev" [query]="list" align="end">Lev</app-sort-btn></th>
                    <th class="num"><app-sort-btn column="sl" [query]="list" align="end">SL</app-sort-btn></th>
                    <th class="num"><app-sort-btn column="tp" [query]="list" align="end">TP</app-sort-btn></th>
                    <th class="num"><app-sort-btn column="liq" [query]="list" align="end">Liq</app-sort-btn></th>
                    <th>Margin mode</th>
                    <th class="num"><app-sort-btn column="pnl" [query]="list" align="end">PnL</app-sort-btn></th>
                    <th class="num"><app-sort-btn column="roi" [query]="list" align="end">ROI</app-sort-btn></th>
                    <th><app-sort-btn column="mode" [query]="list">Mode</app-sort-btn></th>
                    <th></th>
                  </tr>
                </thead>
                <tbody>
                  @for (row of group.rows; track row.id) {
                    <tr>
                      <td>{{ row.symbol }}</td>
                      <td><span class="badge" [class.badge-long]="row.side === 'Buy' || row.side === 'Long'" [class.badge-short]="row.side !== 'Buy' && row.side !== 'Long'">{{ row.side === 'Buy' || row.side === 'Long' ? 'Isolated Long' : 'Isolated Short' }}</span></td>
                      <td class="num">{{ price(row.averageEntryPrice) }}</td>
                      <td class="num">{{ price(row.currentPrice) }}</td>
                      <td class="num">{{ qty(row.quantity) }}</td>
                      <td class="num">{{ money(row.notionalUsdt || notionalUsdt(row.quantity, row.averageEntryPrice)) }}</td>
                      <td class="num">{{ row.initialRiskUsdt ? money(row.initialRiskUsdt) : '—' }}</td>
                      <td class="num">{{ row.marginUsdt ? money(row.marginUsdt) : '—' }}</td>
                      <td class="num">{{ row.leverage ? row.leverage + 'x' : '—' }}</td>
                      <td class="num">{{ row.stopLossPercent ? row.stopLossPercent + '%' : '—' }}{{ row.stopLossPrice ? ' @ ' + price(row.stopLossPrice) : '' }}</td>
                      <td class="num">{{ row.takeProfitPercent ? row.takeProfitPercent + '%' : '—' }}{{ row.takeProfitPrice ? ' @ ' + price(row.takeProfitPrice) : '' }}</td>
                      <td class="num">{{ row.liquidationPrice ? price(row.liquidationPrice) : '—' }}</td>
                      <td>Isolated</td>
                      <td class="num" [class]="pnlClass(row.unrealizedPnL)">{{ signedMoney(row.unrealizedPnL) }}</td>
                      <td class="num" [class]="pnlClass(row.unrealizedPnL)">{{ isolatedRoi(row.unrealizedPnL, row.marginUsdt) || '—' }}</td>
                      <td><span class="badge" [class]="modeBadge(trading.workspace())">{{ trading.workspace() }}</span></td>
                      <td>
                        <button
                          class="btn sm danger"
                          type="button"
                          [disabled]="busyIds().has(row.id)"
                          (click)="requestClose(row)"
                        >{{ busyIds().has(row.id) ? 'Closing…' : 'Close' }}</button>
                      </td>
                    </tr>
                  }
                </tbody>
              </table>
            }
          </section>
        }
      </div>
    }
    <app-confirm-modal
      [open]="!!pending()"
      [title]="'Close live position'"
      [message]="pending() ? ('Flatten ' + pending()!.symbol + ' on Binance with a reduce-only market order when live submission is allowed.') : ''"
      [warning]="'This can send a real Binance USD-M order. A missing fill is not invented from the mark.'"
      [confirmLabel]="'Close on Binance'"
      [danger]="true"
      (cancel)="pending.set(null)"
      (confirm)="confirmClose()"
    />
  `,
})
export class PositionsPage {
  readonly trading = inject(TradingService);
  readonly ui = inject(UiStateService);
  private readonly toast = inject(ToastService);
  readonly price = price;
  readonly qty = qty;
  readonly money = money;
  readonly notionalUsdt = notionalUsdt;
  readonly signedMoney = signedMoney;
  readonly pnlClass = pnlClass;
  readonly modeBadge = modeBadge;
  readonly isolatedRoi = isolatedRoi;
  readonly list = new ListQuery();
  readonly pending = signal<PositionDto | null>(null);
  readonly busyIds = signal<ReadonlySet<string>>(new Set());
  readonly groups = computed(() => {
    const sort = {
      opened: (row: PositionDto) => timeValue(row.openedAt),
      symbol: (row: PositionDto) => row.symbol,
      side: (row: PositionDto) => row.side,
      entry: (row: PositionDto) => row.averageEntryPrice,
      mark: (row: PositionDto) => row.currentPrice,
      qty: (row: PositionDto) => row.quantity,
      size: (row: PositionDto) => row.notionalUsdt || notionalUsdt(row.quantity, row.averageEntryPrice),
      risk: (row: PositionDto) => row.initialRiskUsdt ?? 0,
      margin: (row: PositionDto) => row.marginUsdt ?? 0,
      lev: (row: PositionDto) => row.leverage ?? 0,
      sl: (row: PositionDto) => row.stopLossPercent ?? 0,
      tp: (row: PositionDto) => row.takeProfitPercent ?? 0,
      liq: (row: PositionDto) => row.liquidationPrice ?? 0,
      pnl: (row: PositionDto) => row.unrealizedPnL,
      roi: (row: PositionDto) => row.marginUsdt ? row.unrealizedPnL / row.marginUsdt : 0,
      mode: () => this.trading.workspace(),
    };
    return groupPositionsByStrategy(this.trading.workspacePositions(), this.trading.workspaceBots()).map((group) => ({
      ...group,
      rows: this.list.apply(group.rows, (row) => [row.symbol, row.side], sort),
    }));
  });

  groupKey(key: string): string {
    return `positions-strategy-${key}`;
  }

  requestClose(row: PositionDto): void {
    this.pending.set(row);
  }

  async confirmClose(): Promise<void> {
    const row = this.pending();
    if (!row) {
      return;
    }
    this.pending.set(null);
    this.busyIds.update((ids) => new Set(ids).add(row.id));
    try {
      await this.trading.closePosition(row.id);
      await this.trading.refresh();
      await this.trading.refreshPerformance();
      this.toast.show(
        'Close submitted. The position stays open until Binance reports the fill.',
        `${row.symbol}: the close was sent to Binance as a reduce-only market order.`,
        'error',
      );
    } catch (error) {
      this.toast.show('Close blocked', error instanceof Error ? error.message : 'Could not close this position.', 'error');
    } finally {
      this.busyIds.update((ids) => new Set([...ids].filter((id) => id !== row.id)));
    }
  }
}
