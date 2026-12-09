import { Injectable, signal } from '@angular/core';

/**
 * How the travellers share hotel rooms: the number of rooms, and the occupancy they are searched for (the travellers,
 * or one extra place per room for larger rooms). The API applies the same rules (RoomSetup.cs).
 */
export interface RoomSetup {
  rooms: number;
  guests: number;
}

export type RoomOptionKind = 'double' | 'single' | 'family' | 'separate' | 'larger';

export interface RoomOption {
  kind: RoomOptionKind;
  setup: RoomSetup;
}

/** Double rooms for the party, two per room (the last traveller alone when the number is odd). */
export function defaultRoomSetup(travelers: number): RoomSetup {
  const people = Math.max(1, travelers);
  return { rooms: Math.max(1, Math.ceil(people / 2)), guests: people };
}

/** The room choices that make sense for this many travellers, the default first. */
export function roomOptions(travelers: number): RoomOption[] {
  const people = Math.max(1, travelers);
  const base = defaultRoomSetup(people);
  const options: RoomOption[] = [{ kind: people === 1 ? 'single' : 'double', setup: base }];
  if (people >= 3) options.push({ kind: 'family', setup: { rooms: 1, guests: people } });
  if (people >= 2 && base.rooms !== people) options.push({ kind: 'separate', setup: { rooms: people, guests: people } });
  options.push({ kind: 'larger', setup: { rooms: base.rooms, guests: people + base.rooms } });
  return options;
}

export function sameSetup(a: RoomSetup, b: RoomSetup): boolean {
  return a.rooms === b.rooms && a.guests === b.guests;
}

const KEY = 'tp.roomSetups';

function read(): Record<string, RoomSetup> {
  try {
    const raw = localStorage.getItem(KEY);
    const value = raw ? (JSON.parse(raw) as Record<string, RoomSetup>) : {};
    return value && typeof value === 'object' ? value : {};
  } catch {
    return {};
  }
}

/** The visitor's room choice per plan id (only when it differs from the default); kept in this browser. */
@Injectable({ providedIn: 'root' })
export class RoomSetupService {
  private readonly state = signal<Record<string, RoomSetup>>(read());

  readonly all = this.state.asReadonly();

  /** The chosen setup, or null for the default (double rooms). */
  get(planId: string): RoomSetup | null {
    return this.state()[planId] ?? null;
  }

  set(planId: string, setup: RoomSetup, travelers: number): void {
    const next = { ...this.state() };
    if (sameSetup(setup, defaultRoomSetup(travelers))) delete next[planId];
    else next[planId] = { rooms: setup.rooms, guests: setup.guests };
    this.state.set(next);
    try {
      localStorage.setItem(KEY, JSON.stringify(next));
    } catch {
      /* storage unavailable */
    }
  }
}
