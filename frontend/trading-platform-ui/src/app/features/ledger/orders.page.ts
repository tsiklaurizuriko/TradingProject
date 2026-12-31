import { Component, inject } from '@angular/core';
import { TradingService } from '../../core/trading/trading.service';
import { LedgerBookComponent, LedgerBookTab } from '../../shared/tables/ledger-book';

@Component({
  selector: 'app-orders-page',
  imports: [LedgerBookComponent],
  template: `
    <app-ledger-book
      [orders]="trading.workspaceOrders()"
      initialTab="open"
      [allowedTabs]="orderTabs"
      [showViewAll]="false"
    />
  `,
})
export class OrdersPage {
  readonly trading = inject(TradingService);
  readonly orderTabs: LedgerBookTab[] = ['open', 'history'];

  constructor() {
    void this.trading.loadLedgerBook();
  }
}
