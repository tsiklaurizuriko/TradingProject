import { Component, inject } from '@angular/core';
import { TradingService } from '../../core/trading/trading.service';
import { LedgerBookComponent, LedgerBookTab } from '../../shared/tables/ledger-book';

@Component({
  selector: 'app-fills-page',
  imports: [LedgerBookComponent],
  template: `
    <app-ledger-book
      [orders]="trading.workspaceOrders()"
      initialTab="fills"
      [allowedTabs]="fillTabs"
      [showViewAll]="false"
    />
  `,
})
export class FillsPage {
  readonly trading = inject(TradingService);
  readonly fillTabs: LedgerBookTab[] = ['fills'];

  constructor() {
    void this.trading.loadLedgerBook();
  }
}
