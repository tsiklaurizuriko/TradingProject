import { Component, computed, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { AuthService } from '../../core/auth/auth.service';
import { TradingService } from '../../core/trading/trading.service';
import { ListQuery } from '../../shared/lists/list-query';
import { SortBtnComponent } from '../../shared/lists/list-tools';
import { ToastService } from '../../core/ui/toast.service';
import { UiStateService } from '../../core/ui/ui-state.service';
import { ExchangesPage } from './exchanges.page';

@Component({
  selector: 'app-settings-page',
  imports: [FormsModule, RouterLink, ExchangesPage, SortBtnComponent],
  templateUrl: './settings.page.html',
  styleUrl: './settings.page.scss',
})
export class SettingsPage {
  readonly ui = inject(UiStateService);
  readonly trading = inject(TradingService);
  readonly auth = inject(AuthService);
  private readonly toast = inject(ToastService);
  private readonly router = inject(Router);
  readonly current = signal('General');
  readonly timeframes = ['1m', '5m', '15m', '1h', '4h', '1d'];
  readonly riskQuery = new ListQuery();
  readonly riskRows = computed(() =>
    this.riskQuery.apply(
      this.trading.strategies(),
      (row) => [row.name],
      {
        name: (row) => row.name,
        r: (row) => row.riskPerTradePercent ?? 0,
        sl: (row) => row.stopLossPercent ?? 0,
        tp: (row) => row.takeProfitPercent ?? 0,
        slots: (row) => row.maxSimultaneousPositions ?? 0,
        lev: (row) => row.maxLeverage ?? 0,
      },
    ),
  );
  currentPassword = '';
  newPassword = '';
  confirmPassword = '';
  readonly busy = signal(false);
  readonly tabs = computed(() => {
    return ['General', 'Exchange', 'Trading', 'Risk', 'Notifications', 'Security', 'Appearance'];
  });
  readonly coins = computed(() => {
    const rows = this.trading.markets();
    const list = (rows.length
      ? rows
      : this.trading.tickers()
    ).map((row) => ({ symbol: row.symbol, displayName: row.displayName }));
    const current = this.ui.selectedSymbol();
    if (current && !list.some((row) => row.symbol === current)) {
      return [{ symbol: current, displayName: current }, ...list];
    }
    return list;
  });

  constructor() {
    void this.trading.refreshCatalog();
  }

  testToast(): void {
    this.toast.show('Test toast', 'If this appears, popups for this topic are on.', 'info');
  }

  resetLayout(): void {
    this.ui.resetCollapsed();
    this.toast.show('Layout reset', 'Collapsed panels were expanded.', 'success');
  }

  async changePassword(): Promise<void> {
    if (this.newPassword.length < 8) {
      this.toast.show('Password too short', 'Use at least 8 characters.', 'error');
      return;
    }
    if (this.newPassword !== this.confirmPassword) {
      this.toast.show('Passwords do not match', 'Confirm the new password.', 'error');
      return;
    }
    this.busy.set(true);
    try {
      await this.auth.changePassword(this.currentPassword, this.newPassword);
      this.currentPassword = '';
      this.newPassword = '';
      this.confirmPassword = '';
      this.toast.show('Password changed', 'Use the new password next time you sign in.', 'success');
    } catch {
      this.toast.show(
        'Password not changed',
        'Current password is wrong, or restart the API so change-password is available.',
        'error',
      );
    } finally {
      this.busy.set(false);
    }
  }

  signOut(): void {
    this.auth.logout();
    void this.router.navigateByUrl('/login');
  }
}
