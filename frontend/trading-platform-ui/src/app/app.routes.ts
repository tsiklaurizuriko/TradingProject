import { inject } from '@angular/core';
import { CanActivateFn, Router, Routes } from '@angular/router';
import { Shell } from './layout/shell/shell';
import { liveOnlyGuard } from './live-only.guard';
import { authGuard } from './core/auth/auth.guard';
import { LoginPage } from './features/auth/login.page';
import { DashboardPage } from './features/dashboard/dashboard.page';
import { BotsPage } from './features/bots/bots.page';
import { BotDetailPage } from './features/bots/bot-detail.page';
import { TradingPage } from './features/trading/trading.page';
import { ScannerPage } from './features/markets/scanner.page';
import { WatchlistPage } from './features/markets/watchlist.page';
import { StrategiesPage } from './features/research/strategies.page';
import { BacktestingPage } from './features/research/backtesting.page';
import { PerformancePage } from './features/account/performance.page';
import { PortfolioPage } from './features/account/portfolio.page';
import { OrdersPage } from './features/ledger/orders.page';
import { PositionsPage } from './features/ledger/positions.page';
import { TradesPage } from './features/ledger/trades.page';
import { FillsPage } from './features/ledger/fills.page';
import { RiskPage } from './features/system/risk.page';
import { ExchangesPage } from './features/system/exchanges.page';
import { NotificationsPage } from './features/system/notifications.page';
import { SettingsPage } from './features/system/settings.page';
import { AdminPage } from './features/system/admin.page';

const page = (title: string, subtitle: string) => ({ title, subtitle });

const deskRedirect = (desk: string): CanActivateFn => () =>
  inject(Router).createUrlTree(['/bots'], { queryParams: { desk } });

export const routes: Routes = [
  { path: 'login', component: LoginPage, data: page('Sign in', 'TradeBot access') },
  {
    path: '',
    component: Shell,
    canActivate: [authGuard],
    children: [
      { path: '', pathMatch: 'full', redirectTo: 'dashboard' },
      { path: 'dashboard', component: DashboardPage, data: page('Dashboard', '') },
      { path: 'trading', component: TradingPage, data: page('Trading', '') },
      { path: 'bots', component: BotsPage, data: page('Bots', '') },
      { path: 'bots/:id', component: BotDetailPage, data: page('Bot details', '') },
      { path: 'scanner', component: ScannerPage, data: page('Market Scanner', '') },
      { path: 'watchlist', component: WatchlistPage, data: page('Watchlist', '') },
      { path: 'strategies', component: StrategiesPage, data: page('Strategies', '') },
      { path: 'news', canActivate: [deskRedirect('news')], component: BotsPage },
      { path: 'pump-shorts', canActivate: [deskRedirect('pump')], component: BotsPage },
      { path: 'funding-take', canActivate: [deskRedirect('funding')], component: BotsPage },
      { path: 'strategy-builder', redirectTo: 'strategies' },
      { path: 'backtesting', component: BacktestingPage, data: page('Backtesting', '') },
      { path: 'performance', component: PerformancePage, data: page('Performance', '') },
      { path: 'portfolio', component: PortfolioPage, data: page('Portfolio', '') },
      { path: 'positions', component: PositionsPage, data: page('Positions', '') },
      { path: 'orders', component: OrdersPage, data: page('Orders', '') },
      { path: 'fills', component: FillsPage, data: page('Trade History', '') },
      { path: 'trades', component: TradesPage, data: page('Position History', '') },
      { path: 'risk', component: RiskPage, data: page('Risk Management', '') },
      { path: 'exchanges', component: ExchangesPage, canActivate: [liveOnlyGuard], data: page('Exchange', '') },
      { path: 'notifications', component: NotificationsPage, data: page('Notifications', '') },
      { path: 'settings', component: SettingsPage, data: page('Settings', '') },
      { path: 'admin', component: AdminPage, data: page('Admin', '') },
    ],
  },
  { path: '**', redirectTo: 'dashboard' },
];
