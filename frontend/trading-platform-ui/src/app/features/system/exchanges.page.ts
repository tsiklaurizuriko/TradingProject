import { Component, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { AuthService } from '../../core/auth/auth.service';
import { TradingService } from '../../core/trading/trading.service';
import { ExchangeConnectionDto } from '../../core/trading/trading.models';
import { ToastService } from '../../core/ui/toast.service';

@Component({
  selector: 'app-exchanges-page',
  imports: [FormsModule],
  template: `
    <section class="panel" style="max-width:640px">
      <div class="section-head">
        <div>
          <h2>BINANCE USD-M</h2>
          @if (status()?.message) {
            <p class="tiny">{{ status()!.message }}</p>
          }
        </div>
        <span class="badge" [class.badge-ok]="status()?.liveReady" [class.badge-error]="status() && !status()!.liveReady" [class.badge-stopped]="!status()">{{ status() ? (status()!.liveReady ? 'Ready' : 'Not ready') : loaded() ? 'Unknown' : 'Loading…' }}</span>
      </div>
      <div class="connection-meta">
        <div><span>API key</span><span>{{ status() ? status()!.apiKeyHint || 'Not saved' : '—' }}</span></div>
        <div><span>Spot USDT</span><span>{{ status()?.spotUsdt ?? status()?.usdtFree ?? '—' }}</span></div>
        <div><span>Funding USDT</span><span>{{ status()?.fundingUsdt ?? '—' }}</span></div>
        <div><span>Futures USDT</span><span>{{ status()?.futuresUsdt ?? '—' }}</span></div>
        <div><span>Can trade</span><span>{{ status() ? (status()!.canTrade ? 'Yes' : 'No') : '—' }}</span></div>
        <div><span>Auto-start</span><span>Off</span></div>
      </div>
      <label class="field" style="margin-top:16px">API key
        <input type="text" autocomplete="off" [(ngModel)]="apiKey" />
      </label>
      <label class="field">API secret
        <input type="password" autocomplete="new-password" [(ngModel)]="apiSecret" />
      </label>
      <div class="btn-row" style="margin-top:16px">
        <button class="btn danger" type="button" [disabled]="busy() || !auth.isOperator()" [attr.title]="auth.isOperator() ? null : 'Operator role required'" (click)="save()">Save live key</button>
        <button class="btn secondary" type="button" [disabled]="busy()" (click)="reload()">Test</button>
      </div>
    </section>
  `,
})
export class ExchangesPage {
  readonly trading = inject(TradingService);
  readonly auth = inject(AuthService);
  private readonly toast = inject(ToastService);
  apiKey = '';
  apiSecret = '';
  readonly busy = signal(false);
  readonly status = signal<ExchangeConnectionDto | null>(null);
  readonly loaded = signal(false);

  constructor() {
    void this.reload();
  }

  async reload(): Promise<void> {
    try {
      this.status.set(await this.trading.exchangeStatus());
    } catch {
      this.status.set(null);
    } finally {
      this.loaded.set(true);
    }
  }

  async save(): Promise<void> {
    this.busy.set(true);
    try {
      this.status.set(await this.trading.saveExchangeKeys(this.apiKey, this.apiSecret));
      this.apiSecret = '';
      this.toast.show('Binance key saved', 'Live is ready only after you start a coin on Bots.', 'success', 'connection');
    } catch {
      this.toast.show('Key rejected', 'Binance did not accept this key. Enable Spot trade, keep withdraw off.', 'error', 'connection');
    } finally {
      this.busy.set(false);
    }
  }
}
