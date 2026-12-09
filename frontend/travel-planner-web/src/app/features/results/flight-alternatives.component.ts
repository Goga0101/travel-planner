import { ChangeDetectionStrategy, Component, ElementRef, computed, effect, inject, input, output, signal, viewChild } from '@angular/core';
import { Router } from '@angular/router';
import { Subscription } from 'rxjs';
import { ApiService } from '../../core/api.service';
import { ApiError, toApiError } from '../../core/errors';
import { I18nService } from '../../core/i18n/i18n.service';
import { TranslatePipe } from '../../core/i18n/translate.pipe';
import { FlightAlternativeDto, FlightAlternativesDto, TripPlanSummaryDto } from '../../core/models';
import { ErrorBannerComponent } from '../../shared/error-banner.component';
import { FlightRouteComponent } from '../../shared/flight-route.component';
import { IconComponent } from '../../shared/icon.component';
import { LocalDatePipe, MinutesPipe, MoneyPipe } from '../../shared/pipes';

type AltFilter = 'all' | 'cheaper' | 'faster';

/**
 * "Better option?" popup of a plan card: flights a day earlier or later at either end (or on the same days) that are
 * cheaper or quicker than the plan's. Choosing one makes a plan with that flight and opens its details.
 */
@Component({
  selector: 'app-flight-alternatives',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [TranslatePipe, IconComponent, ErrorBannerComponent, FlightRouteComponent, LocalDatePipe, MoneyPipe, MinutesPipe],
  styles: `
    dialog { width: min(860px, calc(100vw - 32px)); max-height: calc(100dvh - 32px); padding: 0; border: 0; border-radius: var(--radius-lg);
      background: var(--bg); color: var(--text); box-shadow: 0 30px 80px rgba(8, 24, 40, .35); overflow: hidden; }
    dialog[open] { display: flex; flex-direction: column; animation: fa-in 0.18s ease-out; }
    dialog::backdrop { background: rgba(10, 24, 38, .55); backdrop-filter: blur(3px); }
    @keyframes fa-in { from { opacity: 0; transform: translateY(12px) scale(.985); } }
    .fa-head { display: flex; align-items: flex-start; gap: 1rem; padding: 1.1rem 1.35rem; background: var(--navy); color: #fff; }
    .fa-head h2 { margin: 0; font-size: 1.15rem; color: #fff; }
    .fa-head p { margin: 0.2rem 0 0; opacity: 0.85; font-size: 0.88rem; }
    .fa-close { margin-left: auto; flex: none; width: 2.2rem; height: 2.2rem; border-radius: 999px; border: 1px solid rgba(255,255,255,.3);
      background: transparent; color: #fff; cursor: pointer; display: grid; place-items: center; }
    .fa-close:hover { background: rgba(255,255,255,.12); }
    .fa-body { overflow: auto; padding: 1.1rem 1.35rem 1.4rem; display: grid; gap: 0.9rem; }
    .fa-current { display: flex; flex-wrap: wrap; gap: 0.4rem 1.25rem; padding: 0.7rem 1rem; border-radius: var(--radius-md);
      background: var(--primary-soft); color: var(--primary-deep); font-size: 0.92rem; }
    .fa-item { border: 1px solid var(--border); border-radius: var(--radius-md); background: var(--surface); padding: 0.9rem 1rem; display: grid; gap: 0.6rem; }
    .fa-item-head { display: flex; flex-wrap: wrap; align-items: center; gap: 0.5rem 0.9rem; }
    .fa-dates { font-weight: 700; }
    .fa-shift { font-size: 0.78rem; color: var(--text-muted); }
    .fa-tag { font-size: 0.75rem; font-weight: 700; padding: 0.15rem 0.55rem; border-radius: 999px; }
    .fa-tag.cheaper { background: var(--success-soft, #e3f6ec); color: var(--success, #137a45); }
    .fa-tag.faster { background: var(--info-soft, #e6f0fb); color: var(--info, #1d5fa8); }
    .fa-price { margin-left: auto; font-size: 1.25rem; font-weight: 800; }
    .fa-legs { display: grid; gap: 0.5rem; }
    .fa-actions { display: flex; justify-content: flex-end; }
    .fa-skeleton { height: 7rem; border-radius: var(--radius-md); background: linear-gradient(90deg, var(--surface-tint), var(--surface), var(--surface-tint));
      background-size: 200% 100%; animation: fa-sh 1.2s linear infinite; }
    @keyframes fa-sh { to { background-position: -200% 0; } }
    @media (max-width: 640px) { .fa-price { margin-left: 0; width: 100%; } }
  `,
  template: `
    <dialog #dialog (close)="closed.emit()" (click)="backdropClick($event)" aria-labelledby="fa-title">
      @if (plan(); as p) {
        <header class="fa-head">
          <div>
            <h2 id="fa-title">{{ 'alt.title' | t }}</h2>
            <p>{{ p.destination.city }} · {{ p.departureDate | ldate: 'd MMM' }} – {{ p.returnDate | ldate: 'd MMM' }} · {{ 'alt.lead' | t }}</p>
          </div>
          <button type="button" class="fa-close" (click)="close()" [attr.aria-label]="'common.close' | t"><app-icon name="x" [size]="18" /></button>
        </header>
        <div class="fa-body">
          @if (data(); as d) {
            <div class="fa-current">
              <span>{{ 'alt.current' | t }}: <strong>{{ d.currentPrice | money: d.currency }}</strong></span>
              @if (d.currentDurationMinutes) { <span>{{ 'alt.flightTime' | t }}: <strong>{{ d.currentDurationMinutes | minutes }}</strong></span> }
            </div>
            @if (d.alternatives.length) {
              <div class="pill-group" role="radiogroup" [attr.aria-label]="'alt.title' | t">
                @for (o of filterOptions; track o.value) {
                  <button type="button" role="radio" class="pill-btn" [class.active]="filter() === o.value" [attr.aria-checked]="filter() === o.value"
                          (click)="filter.set(o.value)">{{ o.label | t }} ({{ count(o.value) }})</button>
                }
              </div>
              @for (a of visible(); track a.signature) {
                <article class="fa-item">
                  <div class="fa-item-head">
                    <span class="fa-dates">{{ a.departureDate | ldate: 'EEE d MMM' }} – {{ a.returnDate | ldate: 'EEE d MMM' }}</span>
                    <span class="fa-shift">{{ shiftText(a, p) }}</span>
                    @if (a.cheaper && a.priceDifference != null) {
                      <span class="fa-tag cheaper">{{ 'alt.cheaperBy' | t: { amount: (-a.priceDifference | money: a.currency) } }}</span>
                    }
                    @if (a.faster && a.durationDifferenceMinutes != null) {
                      <span class="fa-tag faster">{{ 'alt.fasterBy' | t: { time: (-a.durationDifferenceMinutes | minutes) } }}</span>
                    }
                    @if (a.nightsChange) {
                      <span class="fa-tag">{{ (a.nightsChange > 0 ? 'alt.nightsMore' : 'alt.nightsLess') | t: { count: a.nightsChange > 0 ? a.nightsChange : -a.nightsChange } }}</span>
                    }
                    <span class="fa-price">{{ a.price | money: a.currency }}</span>
                  </div>
                  <div class="fa-legs">
                    <app-flight-route [leg]="a.outbound" />
                    <app-flight-route [leg]="a.inbound" />
                  </div>
                  <div class="fa-actions">
                    <button type="button" class="btn btn-primary btn-sm" [disabled]="choosing() !== null" (click)="choose(p, a)">
                      @if (choosing() === a.signature) { <span class="spinner" aria-hidden="true"></span> }
                      {{ 'alt.choose' | t }} <app-icon name="arrowRight" [size]="15" />
                    </button>
                  </div>
                </article>
              }
            } @else {
              <p class="muted">{{ 'alt.none' | t }}</p>
            }
          } @else if (loading()) {
            <div class="fa-skeleton" aria-busy="true"></div>
            <div class="fa-skeleton" aria-hidden="true"></div>
          }
          <app-error-banner [error]="error()" />
        </div>
      }
    </dialog>
  `,
})
export class FlightAlternativesComponent {
  /** The plan to improve; null closes the popup. */
  readonly plan = input<TripPlanSummaryDto | null>(null);
  readonly closed = output<void>();

  private readonly api = inject(ApiService);
  private readonly router = inject(Router);
  private readonly i18n = inject(I18nService);
  private readonly dialog = viewChild.required<ElementRef<HTMLDialogElement>>('dialog');

  protected readonly data = signal<FlightAlternativesDto | null>(null);
  protected readonly loading = signal(false);
  protected readonly error = signal<ApiError | null>(null);
  protected readonly choosing = signal<string | null>(null);
  protected readonly filter = signal<AltFilter>('all');

  protected readonly filterOptions: { value: AltFilter; label: 'common.all' | 'alt.cheaper' | 'alt.faster' }[] = [
    { value: 'all', label: 'common.all' },
    { value: 'cheaper', label: 'alt.cheaper' },
    { value: 'faster', label: 'alt.faster' },
  ];

  protected readonly visible = computed(() => {
    const f = this.filter();
    return (this.data()?.alternatives ?? []).filter((a) => f === 'all' || (f === 'cheaper' ? a.cheaper : a.faster));
  });

  private request?: Subscription;

  constructor() {
    effect(() => {
      const p = this.plan();
      const dialog = this.dialog().nativeElement;
      this.request?.unsubscribe();
      if (!p) {
        if (dialog.open) dialog.close();
        return;
      }
      this.data.set(null);
      this.error.set(null);
      this.choosing.set(null);
      this.filter.set('all');
      this.loading.set(true);
      if (!dialog.open) dialog.showModal();
      this.request = this.api.getFlightAlternatives(p.id).subscribe({
        next: (d) => {
          this.data.set(d);
          this.loading.set(false);
        },
        error: (e) => {
          this.error.set(toApiError(e));
          this.loading.set(false);
        },
      });
    });
  }

  protected count(f: AltFilter): number {
    return (this.data()?.alternatives ?? []).filter((a) => f === 'all' || (f === 'cheaper' ? a.cheaper : a.faster)).length;
  }

  /** "Out a day earlier · back the same day" relative to the plan. */
  protected shiftText(a: FlightAlternativeDto, p: TripPlanSummaryDto): string {
    const out = dayShift(p.departureDate, a.departureDate);
    const back = dayShift(p.returnDate, a.returnDate);
    const part = (n: number, base: 'alt.out' | 'alt.back') =>
      this.i18n.t(base, { when: this.i18n.t(n < 0 ? 'alt.dayEarlier' : n > 0 ? 'alt.dayLater' : 'alt.sameDay') });
    return `${part(out, 'alt.out')} · ${part(back, 'alt.back')}`;
  }

  protected choose(p: TripPlanSummaryDto, a: FlightAlternativeDto): void {
    this.choosing.set(a.signature);
    this.error.set(null);
    this.api.switchPlanFlight(p.id, a).subscribe({
      next: (r) => {
        this.close();
        void this.router.navigate(this.i18n.path('plans', r.planId));
      },
      error: (e) => {
        this.error.set(toApiError(e));
        this.choosing.set(null);
      },
    });
  }

  protected close(): void {
    this.dialog().nativeElement.close();
  }

  protected backdropClick(event: MouseEvent): void {
    if (event.target === this.dialog().nativeElement) this.close();
  }
}

function dayShift(from: string, to: string): number {
  return Math.round((Date.parse(to) - Date.parse(from)) / 86_400_000);
}
