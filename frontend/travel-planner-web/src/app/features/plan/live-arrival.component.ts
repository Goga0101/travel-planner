import { ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, input, signal } from '@angular/core';
import { Subscription } from 'rxjs';
import { ApiService } from '../../core/api.service';
import { I18nService } from '../../core/i18n/i18n.service';
import { TranslatePipe } from '../../core/i18n/translate.pipe';
import { LiveDepartureDto, LiveStayRouteDto } from '../../core/models';
import { ExternalLinkComponent } from '../../shared/external-link.component';
import { IconComponent } from '../../shared/icon.component';
import { LocalDatePipe } from '../../shared/pipes';
import { ItineraryComponent, modeIcon } from './itinerary.component';

/** How often the board asks again (live times move by the minute) and how often the "in N min" counters tick. */
const REFRESH_MS = 30_000;
const TICK_MS = 10_000;
const FIRST_ROWS = 8;

const PER_LINE = 2;

/** The departures in order, keeping at most <perLine> of each line and direction. */
export function fewPerLine(list: LiveDepartureDto[], perLine: number): LiveDepartureDto[] {
  const seen = new Map<string, number>();
  return list.filter((d) => {
    const key = `${d.mode}|${d.line ?? ''}|${d.headsign ?? ''}`;
    const n = seen.get(key) ?? 0;
    seen.set(key, n + 1);
    return n < perLine;
  });
}

/** Minutes from now until an ISO time (negative when it has passed). */
export function minutesUntil(iso: string | undefined, nowMs: number): number | null {
  if (!iso) return null;
  const t = Date.parse(iso);
  return Number.isFinite(t) ? Math.round((t - nowMs) / 60_000) : null;
}

/** Time until landing, coarse: days when far, hours and minutes when close; null once landed. */
export function untilLanding(iso: string | undefined, nowMs: number): { days?: number; hours?: number; minutes?: number } | null {
  const m = minutesUntil(iso, nowMs);
  if (m === null || m < 0) return null;
  if (m >= 48 * 60) return { days: Math.round(m / (24 * 60)) };
  return { hours: Math.floor(m / 60), minutes: m % 60 };
}

/**
 * Right now at the arrival airport: when the flight lands, the next buses and trains from the airport station (live
 * times where the operator publishes them, highlighted when they lead to the stay) and the way to the stay if one left now.
 * Refreshes itself every 30 seconds while the page is visible.
 */
@Component({
  selector: 'app-live-arrival',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [TranslatePipe, IconComponent, ExternalLinkComponent, LocalDatePipe, ItineraryComponent],
  template: `
    <section class="live-arrival" aria-labelledby="live-title" aria-live="polite">
      <div class="live-head">
        <h3 id="live-title"><span class="live-dot" aria-hidden="true"></span> {{ 'live.title' | t }}</h3>
        <span class="small muted live-clock">
          @if (data(); as d) { {{ 'live.localNow' | t: { place: d.airportCode ?? '', time: d.localTime } }} · }
          {{ 'live.updated' | t: { seconds: ageSeconds() } }}
          <button type="button" class="icon-btn" (click)="load()" [disabled]="loading()" [attr.aria-label]="'live.refresh' | t" [title]="'live.refresh' | t">
            <app-icon name="refresh" [size]="14" />
          </button>
        </span>
      </div>

      @if (data(); as d) {
        @if (d.flightArrivalTime) {
          <div class="live-flight">
            <span class="step-icon"><app-icon name="plane" [size]="16" /></span>
            <span>
              @if (d.flightNumber) { <strong>{{ d.flightNumber }}</strong> · }
              {{ 'live.lands' | t: { date: (d.flightArrivalTime | ldate: 'EEE d MMM'), time: d.flightArrivalTime.slice(11, 16), place: d.airportCode ?? '' } }}
              @if (landing(); as l) {
                <span class="live-countdown">
                  @if (l.days !== undefined) { {{ 'live.inDays' | t: { count: l.days } }} }
                  @else { {{ 'live.inHours' | t: { hours: l.hours ?? 0, minutes: l.minutes ?? 0 } }} }
                </span>
              } @else if (d.flightArrivalAt) {
                <span class="live-countdown">{{ 'live.landed' | t }}</span>
              }
            </span>
            @if (d.flightTrackerUrl) { <app-external-link [href]="d.flightTrackerUrl" [label]="'live.trackFlight' | t" /> }
          </div>
          @if (landing()?.days) { <p class="small muted">{{ 'live.preview' | t }}</p> }
        }

        @if (nowJourney(); as j) {
          <div class="live-now">
            <p>
              <app-icon name="walk" [size]="15" />
              {{ 'live.leaveNow' | t: { time: j.departureTime, arrive: j.arrivalTime, place: d.stayName } }}
              @if (inMinutes(j.departureAt); as m) { <span class="live-countdown">{{ 'live.inMin' | t: { count: m } }}</span> }
            </p>
            <details>
              <summary class="text-link small">{{ 'live.howToGo' | t }}</summary>
              <ol class="route-options"><li app-itinerary class="route-option best" [itinerary]="j" [best]="true"></li></ol>
            </details>
          </div>
        }

        @if (d.departures.length) {
          @if (towardCount()) {
          <div class="pill-group live-filter" role="radiogroup" [attr.aria-label]="'live.title' | t">
            @if (towardCount()) {
              <button type="button" role="radio" class="pill-btn" [class.active]="onlyToward()" [attr.aria-checked]="onlyToward()" (click)="showToward(true)">
                {{ 'live.towardStay' | t: { count: towardCount() } }}
              </button>
            }
            <button type="button" role="radio" class="pill-btn" [class.active]="!onlyToward()" [attr.aria-checked]="!onlyToward()" (click)="showToward(false)">
              {{ 'live.all' | t: { count: upcoming().length } }}
            </button>
          </div>
          }
          <ul class="departures">
            @for (dep of visible(); track dep.departureAt + (dep.line ?? '') + (dep.headsign ?? '') + dep.stop) {
              <li class="departure" [class.toward]="dep.towardStay" [class.cancelled]="dep.cancelled">
                <span class="dep-in" [class.soon]="(inMinutes(dep.departureAt) ?? 99) <= 2">
                  @if ((inMinutes(dep.departureAt) ?? 0) <= 0) { {{ 'live.nowShort' | t }} }
                  @else { {{ inMinutes(dep.departureAt) }}<small>{{ 'live.min' | t }}</small> }
                </span>
                <span class="line-chip" [attr.data-mode]="dep.mode" [style.background]="dep.color ? '#' + dep.color : null"
                      [style.color]="dep.color ? '#fff' : null" [title]="dep.line ?? ''">
                  <app-icon [name]="icon(dep.mode)" [size]="13" /> {{ dep.line ?? '' }}
                </span>
                <span class="dep-text">
                  <strong>→ {{ dep.headsign ?? dep.stop }}</strong>
                  @if (dep.towardStay) { <span class="badge-ok">{{ 'live.toYourStay' | t }}</span> }
                  <br /><span class="small muted">{{ dep.stop }}@if (dep.track) { · {{ 'live.track' | t: { track: dep.track } }} }@if (dep.agency) { · {{ dep.agency }} }</span>
                </span>
                <span class="dep-time">
                  @if (dep.cancelled) { <span class="text-danger">{{ 'live.cancelled' | t }}</span> }
                  @else {
                    <strong>{{ dep.departureTime }}</strong>
                    @if (dep.delayMinutes && dep.delayMinutes > 0) {
                      <span class="dep-delay"><s>{{ dep.scheduledTime }}</s> +{{ dep.delayMinutes }}</span>
                    }
                  }
                  <span class="dep-src" [class.is-live]="dep.realTime">{{ (dep.realTime ? 'live.live' : 'live.timetable') | t }}</span>
                </span>
              </li>
            }
          </ul>
          @if (shown().length > visible().length) {
            <button type="button" class="btn btn-ghost btn-sm" (click)="expanded.set(true)">{{ 'live.more' | t: { count: shown().length } }}</button>
          }
          <p class="small muted">
            {{ (d.anyRealTime ? 'live.noteLive' : 'live.noteTimetable') | t }}
            @if (d.source) { {{ 'live.source' | t: { source: d.source } }} }
          </p>
        } @else if (!loading()) {
          <p class="small muted">{{ 'live.none' | t }}
            @if (d.googleTransitUrl) { <app-external-link [href]="d.googleTransitUrl" [label]="'route.googleTransit' | t" /> }
          </p>
        }
      } @else if (loading()) {
        <p class="muted small"><span class="spinner" aria-hidden="true"></span> {{ 'live.loading' | t }}</p>
      } @else if (failed()) {
        <p class="small muted">{{ 'live.failed' | t }}</p>
      }
    </section>
  `,
})
export class LiveArrivalComponent {
  readonly planId = input.required<string>();
  readonly stay = input<{ name: string; latitude: number; longitude: number } | null>(null);

  private readonly api = inject(ApiService);
  private readonly i18n = inject(I18nService);

  protected readonly data = signal<LiveStayRouteDto | null>(null);
  protected readonly loading = signal(false);
  protected readonly failed = signal(false);
  protected readonly expanded = signal(false);
  private readonly toward = signal<boolean | null>(null);
  private readonly now = signal(Date.now());
  private readonly loadedAt = signal(Date.now());
  private sub?: Subscription;

  protected readonly ageSeconds = computed(() => Math.max(0, Math.round((this.now() - this.loadedAt()) / 1000)));
  protected readonly landing = computed(() => untilLanding(this.data()?.flightArrivalAt, this.now()));
  /** Departures not yet gone (a minute of grace), soonest first. */
  protected readonly upcoming = computed(() =>
    (this.data()?.departures ?? []).filter((d) => (minutesUntil(d.departureAt, this.now()) ?? 0) >= -1));
  protected readonly towardCount = computed(() => this.upcoming().filter((d) => d.towardStay).length);
  /** Towards the stay by default when some lead there; all otherwise. */
  protected readonly onlyToward = computed(() => (this.toward() ?? true) && this.towardCount() > 0);
  protected readonly shown = computed<LiveDepartureDto[]>(() => (this.onlyToward() ? this.upcoming().filter((d) => d.towardStay) : this.upcoming()));
  /** At first a few of each line (an airport shuttle every two minutes would hide the rest), all when expanded. */
  protected readonly visible = computed(() => (this.expanded() ? this.shown() : fewPerLine(this.shown(), PER_LINE).slice(0, FIRST_ROWS)));
  /** The first journey that still can be caught, soonest arrival first. */
  protected readonly nowJourney = computed(() =>
    (this.data()?.journeys ?? []).find((j) => (minutesUntil(j.departureAt, this.now()) ?? 0) >= 0) ?? null);

  constructor() {
    effect(() => {
      this.planId();
      this.stay();
      this.i18n.lang();
      this.data.set(null);
      this.load();
    });
    const refresh = setInterval(() => {
      if (typeof document === 'undefined' || document.visibilityState === 'visible') this.load();
    }, REFRESH_MS);
    const tick = setInterval(() => this.now.set(Date.now()), TICK_MS);
    inject(DestroyRef).onDestroy(() => {
      clearInterval(refresh);
      clearInterval(tick);
      this.sub?.unsubscribe();
    });
  }

  protected load(): void {
    this.sub?.unsubscribe();
    this.loading.set(true);
    this.sub = this.api.getLiveStayRoute(this.planId(), this.stay()).subscribe({
      next: (d) => {
        this.data.set(d);
        this.failed.set(false);
        this.loading.set(false);
        this.loadedAt.set(Date.now());
        this.now.set(Date.now());
      },
      error: () => {
        this.failed.set(true);
        this.loading.set(false);
      },
    });
  }

  protected showToward(only: boolean): void {
    this.toward.set(only);
    this.expanded.set(false);
  }

  protected inMinutes(iso: string | undefined): number | null {
    return minutesUntil(iso, this.now());
  }

  protected icon(mode: string) {
    return modeIcon(mode);
  }
}
