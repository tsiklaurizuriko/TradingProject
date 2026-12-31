import { Injectable, OnDestroy, inject, signal } from '@angular/core';
import { HubConnection, HubConnectionBuilder } from '@microsoft/signalr';
import { environment } from '../../../environments/environment';
import { AuthService } from '../auth/auth.service';
import { PortfolioDto } from '../trading/trading.models';
import { TradingService } from '../trading/trading.service';

@Injectable({ providedIn: 'root' })
export class TradingHubService implements OnDestroy {
  private readonly auth = inject(AuthService);
  private readonly trading = inject(TradingService);
  private connection: HubConnection | null = null;
  readonly connected = signal(false);

  async connect(): Promise<void> {
    if (this.connection) {
      return;
    }
    this.connection = new HubConnectionBuilder()
      .withUrl(environment.hubUrl, {
        accessTokenFactory: () => this.auth.accessToken() ?? '',
      })
      // The default policy gives up after four tries; an API restart takes longer than that.
      .withAutomaticReconnect({ nextRetryDelayInMilliseconds: (retry) => [0, 2_000, 10_000][retry.previousRetryCount] ?? 30_000 })
      .build();
    const connection = this.connection;
    connection.on('ticker', (payload: { symbol: string; price: number; timestamp: string }) => {
      this.trading.applyTicker(payload.symbol, payload.price, payload.timestamp);
    });
    connection.on('overview', (payload: PortfolioDto) => {
      this.trading.applyOverview(payload);
    });
    connection.onreconnecting(() => this.connected.set(false));
    connection.onreconnected(() => this.connected.set(true));
    connection.onclose(() => {
      if (this.connection === connection) {
        this.connected.set(false);
        this.connection = null;
      }
    });
    try {
      await connection.start();
    } catch (error) {
      // A dead connection must not block the next connect().
      if (this.connection === connection) {
        this.connection = null;
      }
      throw error;
    }
    this.connected.set(this.connection === connection);
  }

  async disconnect(): Promise<void> {
    const connection = this.connection;
    if (!connection) {
      return;
    }
    this.connection = null;
    this.connected.set(false);
    await connection.stop();
  }

  ngOnDestroy(): void {
    void this.disconnect();
  }
}
