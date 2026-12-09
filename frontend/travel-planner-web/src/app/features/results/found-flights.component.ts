import { ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, input, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { ApiService } from '../../core/api.service';
import { I18nService } from '../../core/i18n/i18n.service';
import { TranslationKey } from '../../core/i18n/en';
import { TranslatePipe } from '../../core/i18n/translate.pipe';
import { FoundFlightDto } from '../../core/models';
import { ExternalLinkComponent } from '../../shared/external-link.component';
import { FlightRouteComponent, FlightTicketsComponent } from '../../shared/flight-route.component';
import { LocalDatePipe, MinutesPipe, MoneyPipe, StopsPipe } from '../../shared/pipes';

type FlightSort = 'Best' | 'PriceAsc' | 'Duration' | 'Departure';
type TicketFilter = 'all' | 'single' | 'self';
const PAGE = 20;

const totalMinutes = (f: FoundFlightDto) => (f.outbound.durationMinutes ?? 1e6) + (f.inbound.durationMinutes ?? 1e6);
const maxStops = (f: FoundFlightDto) => Math.max(f.outbound.stops, f.inbound.stops);
const longestLeg = (f: FoundFlightDto) => Math.max(f.outbound.durationMinutes ?? 0, f.inbound.durationMinutes ?? 0);

/**
 * "Best" order, as the server's balanced priority: price relative to the cheapest plus half the extra time relative to the
 * quickest (a trip twice as long counts like 50 % more money).
 */
export function bestOrder(list: FoundFlightDto[]): FoundFlightDto[] {
  const known = list.map(totalMinutes).filter((m) => m < 1e6);
  if (!list.length || !known.length) return [...list].sort((a, b) => a.price - b.price);
  const minPrice = Math.max(1, Math.min(...list.map((f) => f.price)));
  const quickest = Math.max(30, Math.min(...known));
  const average = known.reduce((a, b) => a + b, 0) / known.length;
  const key = (f: FoundFlightDto) => {
    const m = totalMinutes(f);
    return f.price / minPrice + 0.5 * ((m < 1e6 ? m : average) / quickest - 1);
  };
  return [...list].sort((a, b) => key(a) - key(b) || a.price - b.price);
}

/** A direction much longer than the quickest to the same city (long waits between flights); same limits as the server. */
export function isLongWait(minutes: number | undefined, quickest: number | undefined): boolean {
  if (!minutes || !quickest) return false;
  return minutes > Math.min(Math.max(quickest * 2.5, quickest + 8 * 60), Math.max(20 * 60, quickest * 1.3));
}

/** Every flight the search found (not only those in plans), sortable cheapest/most expensive first and filterable. */
@Component({
  selector: 'app-found-flights',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FormsModule, TranslatePipe, LocalDatePipe, MoneyPipe, MinutesPipe, StopsPipe, ExternalLinkComponent, FlightRouteComponent, FlightTicketsComponent],
  template: `
    @if (flights().length) {
      <section class="found-flights card" aria-labelledby="flights-title">
        <h2 id="flights-title">{{ 'flights.title' | t: { count: flights().length } }}</h2>
        <p class="muted small">{{ 'flights.lead' | t }}</p>

        <div class="flights-filters">
          <div class="field inline">
            <label for="flight-sort">{{ 'results.sortBy' | t }}</label>
            <select id="flight-sort" [ngModel]="sort()" (ngModelChange)="sort.set($event); shown.set(PAGE)">
              @for (o of sortOptions; track o.value) { <option [ngValue]="o.value">{{ o.label | t }}</option> }
            </select>
          </div>
          <div class="field inline">
            <label for="flight-stops">{{ 'search.maxStops' | t }}</label>
            <select id="flight-stops" [ngModel]="stops()" (ngModelChange)="stops.set($event); shown.set(PAGE)">
              @for (o of stopOptions; track o.value) { <option [ngValue]="o.value">{{ o.label | t: { count: o.value ?? 0 } }}</option> }
            </select>
          </div>
          <div class="field inline">
            <label for="flight-type">{{ 'flights.type' | t }}</label>
            <select id="flight-type" [ngModel]="type()" (ngModelChange)="type.set($event); shown.set(PAGE)">
              @for (o of typeOptions; track o.value) { <option [ngValue]="o.value">{{ o.label | t }}</option> }
            </select>
          </div>
          <div class="field inline">
            <label for="flight-hours">{{ 'flights.maxHours' | t }}</label>
            <select id="flight-hours" [ngModel]="maxHours()" (ngModelChange)="maxHours.set($event); shown.set(PAGE)">
              @for (h of hourOptions; track h) { <option [ngValue]="h">{{ h === null ? ('common.any' | t) : ('flights.upToHours' | t: { count: h }) }}</option> }
            </select>
          </div>
          <div class="field inline">
            <label for="flight-max">{{ 'flights.maxPrice' | t }}</label>
            <input id="flight-max" type="number" min="0" [placeholder]="'common.any' | t" (input)="setMaxPrice($any($event.target).value)" />
          </div>
          @if (destinations().length > 1) {
            <div class="field inline">
              <label for="flight-dest">{{ 'results.destination' | t }}</label>
              <select id="flight-dest" [ngModel]="destination()" (ngModelChange)="destination.set($event)">
                <option value="">{{ 'common.all' | t }}</option>
                @for (d of destinations(); track d.id) { <option [value]="d.id">{{ d.city }}</option> }
              </select>
            </div>
          }
        </div>

        @if (visible().length) {
          <table class="flights-table">
            <thead>
              <tr>
                <th scope="col">{{ 'results.destination' | t }}</th>
                <th scope="col">{{ 'flights.route' | t }}</th>
                <th scope="col">{{ 'flights.price' | t }}</th>
                <th scope="col"><span class="visually-hidden">{{ 'flights.book' | t }}</span></th>
              </tr>
            </thead>
            <tbody>
              @for (f of visible().slice(0, shown()); track $index) {
                <tr [class.over]="!f.withinBudget">
                  <td>
                    <strong>{{ f.destination.city }}</strong>
                    <div class="small muted">{{ f.departureDate | ldate: 'd MMM' }} – {{ f.returnDate | ldate: 'd MMM' }}</div>
                    @if (f.selfTransfer) { <span class="badge-self">{{ 'flight.selfTransferBadge' | t }}</span> }
                  </td>
                  <td>
                    <div><app-flight-route [leg]="f.outbound" /></div>
                    <div class="small muted">{{ f.outbound.departureLocal | ldate: 'EEE d MMM HH:mm' }} · {{ f.outbound.durationMinutes | minutes }} · {{ f.outbound.stops | stops }}
                      @if (longOut(f)) { <span class="badge-wait">{{ 'flights.longWait' | t }}</span> }</div>
                    <div><app-flight-route [leg]="f.inbound" /></div>
                    <div class="small muted">{{ f.inbound.departureLocal | ldate: 'EEE d MMM HH:mm' }} · {{ f.inbound.durationMinutes | minutes }} · {{ f.inbound.stops | stops }}
                      @if (longBack(f)) { <span class="badge-wait">{{ 'flights.longWait' | t }}</span> }</div>
                  </td>
                  <td class="price">
                    {{ f.price | money: f.currency }}
                    @if (!f.withinBudget) { <div class="small">{{ 'flights.overBudget' | t }}</div> }
                  </td>
                  <td class="flight-actions">
                    <button type="button" class="btn btn-sm btn-dark" [disabled]="opening() !== null" (click)="openDetails(f)">
                      @if (opening() === f.index) { <span class="spinner" aria-hidden="true"></span> }
                      {{ 'flights.details' | t }}
                    </button>
                    @if (failed() === f.index) { <p class="small field-error">{{ 'flights.detailsFailed' | t }}</p> }
                    @if (f.tickets.length > 1) {
                      <details>
                        <summary>{{ 'flights.ticketsCount' | t: { count: f.tickets.length } }}</summary>
                        <app-flight-tickets [tickets]="f.tickets" [selfTransfer]="f.selfTransfer" />
                      </details>
                    } @else {
                      <app-external-link class="book-link" [href]="f.bookingUrl" [label]="'flights.book' | t" [fallback]="'flights.noLink' | t" />
                    }
                  </td>
                </tr>
              }
            </tbody>
          </table>
          @if (visible().length > shown()) {
            <button type="button" class="btn btn-ghost" (click)="shown.set(shown() + PAGE)">
              {{ 'flights.showMore' | t: { count: visible().length - shown() } }}
            </button>
          }
        } @else {
          <p class="muted">{{ 'flights.none' | t }}</p>
        }
      </section>
    }
  `,
})
export class FoundFlightsComponent {
  readonly searchId = input.required<string>();
  /** The UI language: city names come localized from the API, so the list reloads when it changes. */
  readonly lang = input('');

  private readonly api = inject(ApiService);
  private readonly destroyRef = inject(DestroyRef);
  private readonly router = inject(Router);
  private readonly i18n = inject(I18nService);

  protected readonly PAGE = PAGE;
  protected readonly flights = signal<FoundFlightDto[]>([]);
  protected readonly sort = signal<FlightSort>('Best');
  /** Longest a direction may take, in hours (null = any). */
  protected readonly maxHours = signal<number | null>(null);
  protected readonly hourOptions: (number | null)[] = [null, 5, 8, 12, 18];
  /** The flight whose plan is being made (its index), and one that could not be opened. */
  protected readonly opening = signal<number | null>(null);
  protected readonly failed = signal<number | null>(null);
  protected readonly maxPrice = signal<number | null>(null);
  protected readonly stops = signal<number | null>(null);
  protected readonly type = signal<TicketFilter>('all');
  protected readonly destination = signal('');
  protected readonly shown = signal(PAGE);

  protected readonly sortOptions: { value: FlightSort; label: TranslationKey }[] = [
    { value: 'Best', label: 'flights.sort.Best' },
    { value: 'PriceAsc', label: 'flights.sort.PriceAsc' },
    { value: 'Duration', label: 'flights.sort.Duration' },
    { value: 'Departure', label: 'flights.sort.Departure' },
  ];

  protected readonly stopOptions: { value: number | null; label: TranslationKey }[] = [
    { value: null, label: 'common.all' },
    { value: 0, label: 'search.directOnly' },
    { value: 1, label: 'search.upToStops' },
    { value: 2, label: 'search.upToStops' },
  ];
  protected readonly typeOptions: { value: TicketFilter; label: TranslationKey }[] = [
    { value: 'all', label: 'common.all' },
    { value: 'single', label: 'flights.typeSingle' },
    { value: 'self', label: 'flights.typeSelf' },
  ];

  protected readonly destinations = computed(() =>
    [...new Map(this.flights().map((f) => [f.destination.id, f.destination])).values()].sort((a, b) => a.city.localeCompare(b.city)),
  );

  protected readonly visible = computed(() => {
    const max = this.maxPrice();
    const stops = this.stops();
    const type = this.type();
    const dest = this.destination();
    const hours = this.maxHours();
    const list = this.flights().filter(
      (f) =>
        (max === null || f.price <= max) &&
        (hours === null || longestLeg(f) <= hours * 60) &&
        (stops === null || maxStops(f) <= stops) &&
        (type === 'all' || (type === 'self') === f.selfTransfer) &&
        (!dest || f.destination.id === dest),
    );
    if (this.sort() === 'Best') return bestOrder(list);
    const by: Record<Exclude<FlightSort, 'Best'>, (a: FoundFlightDto, b: FoundFlightDto) => number> = {
      PriceAsc: (a, b) => a.price - b.price,
      Duration: (a, b) => totalMinutes(a) - totalMinutes(b) || a.price - b.price,
      Departure: (a, b) => a.outbound.departureLocal.localeCompare(b.outbound.departureLocal) || a.price - b.price,
    };
    return [...list].sort(by[this.sort() as Exclude<FlightSort, 'Best'>]);
  });

  /** The quickest direction to each city (minutes), to flag trips with long waits between flights. */
  private readonly quickest = computed(() => {
    const out = new Map<string, number>();
    const back = new Map<string, number>();
    const keep = (m: Map<string, number>, id: string, v?: number) => { if (v && v < (m.get(id) ?? Infinity)) m.set(id, v); };
    for (const f of this.flights()) {
      keep(out, f.destination.id, f.outbound.durationMinutes);
      keep(back, f.destination.id, f.inbound.durationMinutes);
    }
    return { out, back };
  });

  protected longOut(f: FoundFlightDto): boolean {
    return isLongWait(f.outbound.durationMinutes, this.quickest().out.get(f.destination.id));
  }

  protected longBack(f: FoundFlightDto): boolean {
    return isLongWait(f.inbound.durationMinutes, this.quickest().back.get(f.destination.id));
  }

  /** Opens the flight's own plan (made on the server the first time: stay, transfers and costs). */
  protected openDetails(f: FoundFlightDto): void {
    this.opening.set(f.index);
    this.failed.set(null);
    this.api.planFoundFlight(this.searchId(), f.index).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: (r) => {
        this.opening.set(null);
        void this.router.navigate(this.i18n.path('plans', r.planId));
      },
      error: () => {
        this.opening.set(null);
        this.failed.set(f.index);
      },
    });
  }

  constructor() {
    effect(() => {
      const id = this.searchId();
      this.lang();
      this.api
        .getFoundFlights(id)
        .pipe(takeUntilDestroyed(this.destroyRef))
        .subscribe({ next: (list) => this.flights.set(list), error: () => this.flights.set([]) });
    });
  }

  protected setMaxPrice(value: string): void {
    const n = Number(value);
    this.maxPrice.set(value === '' || !Number.isFinite(n) ? null : n);
    this.shown.set(PAGE);
  }
}
