import {
  Component,
  ElementRef,
  OnDestroy,
  afterNextRender,
  effect,
  input,
  viewChild,
} from '@angular/core';
import {
  CandlestickSeries,
  HistogramSeries,
  IChartApi,
  ISeriesApi,
  LineSeries,
  UTCTimestamp,
  createChart,
  createSeriesMarkers,
} from 'lightweight-charts';
import { KlineBarDto, PositionDto, SignalDto, TradeDto, PatternOverlay, signalMark } from '../../core/trading/trading.models';

type ChartMarker = {
  time: UTCTimestamp;
  position: 'aboveBar' | 'belowBar';
  color: string;
  shape: 'circle' | 'arrowUp' | 'arrowDown';
  text: string;
};

@Component({
  selector: 'app-trading-chart',
  template: `
    <div class="chart-canvas" #host></div>
    @if (!bars().length) {
      <p class="chart-empty">{{ emptyText() }}</p>
    }
  `,
  styles: [`
    :host { display:block; position:relative; height:100%; min-height:0; }
    .chart-canvas { height:100%; min-height:240px; }
    .chart-empty {
      position:absolute;
      inset:0;
      display:grid;
      place-items:center;
      margin:0;
      color: var(--text-secondary);
      pointer-events:none;
    }
  `],
})
export class TradingChartComponent implements OnDestroy {
  private readonly host = viewChild.required<ElementRef<HTMLDivElement>>('host');
  readonly bars = input<KlineBarDto[]>([]);
  readonly positions = input<PositionDto[]>([]);
  readonly trades = input<TradeDto[]>([]);
  readonly signals = input<SignalDto[]>([]);
  readonly symbol = input('BTCUSDT');
  readonly livePrice = input<number | null>(null);
  readonly emptyText = input('Loading chart…');
  readonly patternOverlay = input<PatternOverlay | null>(null);

  private chart?: IChartApi;
  private candles?: ISeriesApi<'Candlestick'>;
  private volume?: ISeriesApi<'Histogram'>;
  private emaFast?: ISeriesApi<'Line'>;
  private emaSlow?: ISeriesApi<'Line'>;
  private neckline?: ISeriesApi<'Line'>;
  private markers?: { setMarkers(markers: object[]): void };
  private resize?: ResizeObserver;
  private fitKey = '';

  constructor() {
    afterNextRender(() => this.build());
    effect(() => {
      this.bars();
      this.positions();
      this.trades();
      this.signals();
      this.symbol();
      this.livePrice();
      this.patternOverlay();
      this.render();
    });
  }

  ngOnDestroy(): void {
    this.resize?.disconnect();
    this.chart?.remove();
  }

  private build(): void {
    const el = this.host().nativeElement;
    const width = Math.max(el.clientWidth, 1);
    const height = Math.max(el.clientHeight, 240);
    this.chart = createChart(el, {
      autoSize: true,
      width,
      height,
      layout: {
        background: { color: '#111a2a' },
        textColor: '#8d9bb0',
        fontFamily: 'Inter, sans-serif',
        fontSize: 11,
      },
      grid: {
        vertLines: { color: '#1e2b40' },
        horzLines: { color: '#1e2b40' },
      },
      rightPriceScale: { borderColor: '#1e2b40' },
      timeScale: { borderColor: '#1e2b40', timeVisible: true },
      crosshair: { mode: 0 },
    });
    this.candles = this.chart.addSeries(CandlestickSeries, {
      upColor: '#00c853',
      downColor: '#ff3d57',
      borderUpColor: '#00c853',
      borderDownColor: '#ff3d57',
      wickUpColor: '#00c853',
      wickDownColor: '#ff3d57',
    });
    this.volume = this.chart.addSeries(HistogramSeries, {
      priceScaleId: 'vol',
      priceFormat: { type: 'volume' },
    });
    this.chart.priceScale('vol').applyOptions({ scaleMargins: { top: 0.78, bottom: 0 } });
    this.emaFast = this.chart.addSeries(LineSeries, { color: '#1677ff', lineWidth: 2, priceLineVisible: false });
    this.emaSlow = this.chart.addSeries(LineSeries, { color: '#ffb020', lineWidth: 2, priceLineVisible: false });
    this.neckline = this.chart.addSeries(LineSeries, { color: '#b388ff', lineWidth: 1, lineStyle: 2, priceLineVisible: false });
    this.markers = createSeriesMarkers(this.candles, []) as { setMarkers(markers: object[]): void };
    this.resize = new ResizeObserver(() => {
      if (!this.chart) {
        return;
      }
      const nextWidth = el.clientWidth;
      const nextHeight = el.clientHeight;
      if (nextWidth > 0 && nextHeight > 0) {
        this.chart.resize(nextWidth, nextHeight);
      }
    });
    this.resize.observe(el);
    this.render();
  }

  private render(): void {
    if (!this.chart || !this.candles || !this.volume || !this.emaFast || !this.emaSlow) {
      return;
    }
    const bars = withLivePrice(this.bars(), this.livePrice());
    this.candles.setData(
      bars.map((bar) => ({
        time: bar.time as UTCTimestamp,
        open: Number(bar.open),
        high: Number(bar.high),
        low: Number(bar.low),
        close: Number(bar.close),
      })),
    );
    this.volume.setData(
      bars.map((bar) => ({
        time: bar.time as UTCTimestamp,
        value: Number(bar.volume),
        color: Number(bar.close) >= Number(bar.open) ? 'rgba(0,200,83,0.35)' : 'rgba(255,61,87,0.35)',
      })),
    );
    this.emaFast.setData(ema(bars, 20));
    this.emaSlow.setData(ema(bars, 50));
    const markers = collapseMarkers([
      ...this.signals()
        .filter((item) => item.symbol === this.symbol())
        .flatMap((item) => {
          const mark = signalMark(item.signalType);
          const time = snapToBar(item.timestamp, bars);
          if (!time || mark === 'FLAT') {
            return [];
          }
          const buy = mark === 'BUY';
          return [{
            time,
            position: buy ? ('belowBar' as const) : ('aboveBar' as const),
            color: buy ? '#00c853' : mark === 'EXIT' ? '#ffb020' : '#ff3d57',
            shape: buy ? ('arrowUp' as const) : ('arrowDown' as const),
            text: mark,
          }];
        }),
      ...this.positions()
        .filter((item) => item.symbol === this.symbol())
        .flatMap((item) => {
          const time = snapToBar(item.openedAt, bars);
          return time
            ? [{
                time,
                position: 'belowBar' as const,
                color: '#36a3ff',
                shape: 'circle' as const,
                text: 'ENTRY',
              }]
            : [];
        }),
      ...this.trades()
        .filter((item) => item.symbol === this.symbol() && item.closedAt)
        .flatMap((item) => {
          const time = snapToBar(item.closedAt, bars);
          return time
            ? [{
                time,
                position: 'aboveBar' as const,
                color: item.pnL >= 0 ? '#00c853' : '#ff3d57',
                shape: 'arrowDown' as const,
                text: 'EXIT',
              }]
            : [];
        }),
      ...patternMarks(this.patternOverlay(), bars),
    ]);
    this.markers?.setMarkers(markers);
    const overlay = this.patternOverlay();
    if (this.neckline) {
      if (overlay?.neckline && bars.length) {
        this.neckline.setData(bars.map((bar) => ({ time: bar.time as UTCTimestamp, value: Number(overlay.neckline) })));
      } else {
        this.neckline.setData([]);
      }
    }
    const fitKey = bars.length ? `${this.symbol()}|${bars[0].time}|${this.bars().length}` : '';
    if (bars.length && fitKey !== this.fitKey) {
      this.fitKey = fitKey;
      this.chart.timeScale().fitContent();
    }
  }
}

function ema(bars: KlineBarDto[], period: number) {
  const k = 2 / (period + 1);
  let prev = 0;
  return bars.map((bar, index) => {
    const close = Number(bar.close);
    prev = index === 0 ? close : close * k + prev * (1 - k);
    return { time: bar.time as UTCTimestamp, value: prev };
  });
}

function withLivePrice(bars: KlineBarDto[], live: number | null): KlineBarDto[] {
  const price = Number(live);
  if (!bars.length || !Number.isFinite(price) || price <= 0) {
    return bars;
  }
  const last = bars[bars.length - 1];
  const step = barStep(bars);
  const now = Math.floor(Date.now() / 1000);
  if (now < last.time) {
    return bars;
  }
  if (now < last.time + step) {
    return [
      ...bars.slice(0, -1),
      {
        ...last,
        close: price,
        high: Math.max(Number(last.high), price),
        low: Math.min(Number(last.low), price),
      },
    ];
  }
  const aligned = Math.floor(now / step) * step;
  const time = aligned > last.time ? aligned : last.time + step;
  return [
    ...bars,
    {
      time,
      open: Number(last.close),
      high: Math.max(Number(last.close), price),
      low: Math.min(Number(last.close), price),
      close: price,
      volume: Number(last.volume),
    },
  ];
}

function barStep(bars: KlineBarDto[]): number {
  if (bars.length < 2) {
    return 60;
  }
  return Math.max(1, bars[bars.length - 1].time - bars[bars.length - 2].time);
}

function snapToBar(raw: string | null | undefined, bars: KlineBarDto[]): UTCTimestamp | null {
  if (!raw || !bars.length) {
    return null;
  }
  const unix = Math.floor(Date.parse(raw) / 1000);
  if (!Number.isFinite(unix)) {
    return null;
  }
  const first = bars[0].time;
  const last = bars[bars.length - 1].time;
  const step = barStep(bars);
  if (unix < first || unix >= last + step) {
    return null;
  }
  let lo = 0;
  let hi = bars.length - 1;
  let match = first;
  while (lo <= hi) {
    const mid = (lo + hi) >> 1;
    if (bars[mid].time <= unix) {
      match = bars[mid].time;
      lo = mid + 1;
    } else {
      hi = mid - 1;
    }
  }
  return match as UTCTimestamp;
}

function collapseMarkers(markers: ChartMarker[]): ChartMarker[] {
  const seen = new Set<string>();
  const next: ChartMarker[] = [];
  for (const marker of [...markers].sort((a, b) => Number(a.time) - Number(b.time))) {
    const key = `${marker.time}|${marker.text}`;
    if (seen.has(key)) {
      continue;
    }
    seen.add(key);
    next.push(marker);
  }
  return next;
}

function patternMarks(overlay: PatternOverlay | null, bars: KlineBarDto[]): ChartMarker[] {
  if (!overlay) {
    return [];
  }
  const marks: ChartMarker[] = [];
  const push = (raw: string | null | undefined, text: string, color: string) => {
    const time = snapToBar(raw, bars);
    if (!time) {
      return;
    }
    marks.push({
      time,
      position: 'belowBar',
      color,
      shape: 'circle',
      text,
    });
  };
  push(overlay.detection ?? null, 'DETECT', '#b388ff');
  push(overlay.confirmation ?? null, 'CONFIRM', '#00c853');
  push(overlay.entry ?? null, 'TRIGGER', '#36a3ff');
  return marks;
}
