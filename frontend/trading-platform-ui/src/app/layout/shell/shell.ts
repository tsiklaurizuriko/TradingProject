import { Component, DestroyRef, computed, effect, inject, signal } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { NavigationEnd, Router, RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { filter, map } from 'rxjs';
import { AuthService } from '../../core/auth/auth.service';
import { TradingHubService } from '../../core/realtime/trading-hub.service';
import { TradingService } from '../../core/trading/trading.service';
import { buildHealthChecks, formatClock, healthBadge } from '../../core/trading/trading.models';
import { ToastService } from '../../core/ui/toast.service';
import { TradingMode, UiStateService } from '../../core/ui/ui-state.service';
import { IconComponent } from '../../shared/icon/icon';
import { EmergencyStopComponent } from '../../shared/emergency/emergency-stop';
import { ToastHostComponent } from '../../shared/toast/toast-host';

interface NavItem {
  path: string;
  label: string;
  icon: string;
}

@Component({
  selector: 'app-shell',
  imports: [RouterOutlet, RouterLink, RouterLinkActive, IconComponent, EmergencyStopComponent, ToastHostComponent],
  templateUrl: './shell.html',
  styleUrl: './shell.scss',
})
export class Shell {
  readonly trading = inject(TradingService);
  readonly hub = inject(TradingHubService);
  readonly ui = inject(UiStateService);
  readonly auth = inject(AuthService);
  private readonly toast = inject(ToastService);
  private readonly router = inject(Router);
  readonly formatClock = formatClock;

  readonly groups = computed(() => [
    {
      label: 'Home',
      items: [
        { path: '/dashboard', label: 'Dashboard', icon: 'dashboard' },
        { path: '/positions', label: 'Positions', icon: 'positions' },
        { path: '/bots', label: 'Bots', icon: 'bot' },
        { path: '/trading', label: 'Trading', icon: 'candles' },
        { path: '/performance', label: 'Performance', icon: 'chart' },
      ],
    },
    {
      label: 'Markets',
      items: [
        { path: '/scanner', label: 'Market Scanner', icon: 'scan' },
        { path: '/watchlist', label: 'Watchlist', icon: 'star' },
      ],
    },
    {
      label: 'Analysis',
      items: [
        { path: '/strategies', label: 'Strategies', icon: 'layers' },
        { path: '/risk', label: 'Risk Management', icon: 'shield' },
        { path: '/backtesting', label: 'Backtesting', icon: 'flask' },
      ],
    },
    {
      label: 'Account',
      items: [
        { path: '/portfolio', label: 'Portfolio', icon: 'pie' },
        { path: '/orders', label: 'Orders', icon: 'orders' },
        { path: '/fills', label: 'Trade History', icon: 'trades' },
        { path: '/trades', label: 'Position History', icon: 'chart' },
      ],
    },
    {
      label: 'System',
      items: [
        { path: '/exchanges', label: 'Exchange', icon: 'plug' },
        { path: '/notifications', label: 'Notifications', icon: 'bell' },
        { path: '/settings', label: 'Settings', icon: 'settings' },
        { path: '/admin', label: 'Admin', icon: 'admin' },
      ],
    },
  ]);

  readonly page = toSignal(
    this.router.events.pipe(
      filter((event): event is NavigationEnd => event instanceof NavigationEnd),
      map(() => this.routeMeta()),
    ),
    { initialValue: this.routeMeta() },
  );

  readonly currentUrl = toSignal(
    this.router.events.pipe(
      filter((event): event is NavigationEnd => event instanceof NavigationEnd),
      map((event) => event.urlAfterRedirects),
    ),
    { initialValue: this.router.url },
  );

  readonly systems = computed(() =>
    buildHealthChecks({
      health: this.trading.health(),
      restOk: this.trading.restOk(),
      restLatencyMs: this.trading.restLatencyMs(),
      hubConnected: this.hub.connected(),
      bots: this.trading.overview() ? this.trading.workspaceBots() : null,
    }),
  );

  readonly connection = computed(() => healthBadge(this.systems()));

  /** The compact sidebar only has room for the dot, so the badge carries the details as its title. */
  readonly healthTitle = computed(() =>
    [`Health: ${this.connection().label}`, ...this.systems().filter((item) => item.tone !== 'ok').map((item) => `${item.label}: ${item.detail}`)].join('\n'),
  );

  readonly userLabel = computed(() => this.auth.current()?.email ?? 'Administrator');
  private readonly enteredLiveSetupPage = signal(false);

  constructor() {
    effect(() => {
      const url = this.currentUrl();
      if (this.ui.liveSetup() && url.startsWith('/exchanges')) {
        this.enteredLiveSetupPage.set(true);
      }
      if (!this.ui.showLiveChrome() && url.startsWith('/exchanges')) {
        void this.router.navigateByUrl('/dashboard');
      } else if (
        this.enteredLiveSetupPage() &&
        this.ui.liveSetup() &&
        !this.ui.isLive() &&
        !url.startsWith('/exchanges')
      ) {
        this.ui.endLiveSetup();
        this.enteredLiveSetupPage.set(false);
      }
      if (!this.ui.liveSetup()) {
        this.enteredLiveSetupPage.set(false);
      }
    });
    // Without this the poll and the hub keep running on the login page with the old token.
    inject(DestroyRef).onDestroy(() => {
      this.destroyed = true;
      if (this.hubRetry !== null) {
        clearInterval(this.hubRetry);
      }
      this.trading.stopOverviewPoll();
      void this.hub.disconnect().catch(() => undefined);
    });
    void this.bootstrap();
  }

  private destroyed = false;
  private hubRetry: ReturnType<typeof setInterval> | null = null;

  private async bootstrap(): Promise<void> {
    await Promise.all([this.trading.refresh(), this.trading.refreshMarkets(), this.trading.refreshHealth(), this.trading.refreshRisk(), this.trading.refreshCatalog(), this.trading.refreshPerformance()]);
    if (this.destroyed) {
      return;
    }
    this.ui.setMode('live', true);
    this.trading.startOverviewPoll(() => this.hub.connected());
    // connect() does nothing while a connection is alive or reconnecting by itself.
    this.hubRetry = setInterval(() => void this.hub.connect().catch(() => undefined), 30_000);
    try {
      await this.hub.connect();
    } catch {
      if (!this.destroyed) {
        this.toast.show('Realtime offline', 'REST data still loads. SignalR hub is not connected.', 'error', 'connection');
      }
    }
  }

  private routeMeta(): { title: string; subtitle: string } {
    let route = this.router.routerState.snapshot.root;
    while (route.firstChild) {
      route = route.firstChild;
    }
    return {
      title: String(route.data['title'] ?? 'TradeBot'),
      subtitle: String(route.data['subtitle'] ?? 'Automate. Backtest. Trade.'),
    };
  }

  async setMode(mode: TradingMode): Promise<void> {
    const result = this.ui.setMode(mode, true);
    this.toast.show(result.accepted ? 'Live mode' : 'Mode blocked', result.message, result.accepted ? 'info' : 'error');
  }

  logout(): void {
    this.auth.logout();
    void this.router.navigateByUrl('/login');
  }
}
