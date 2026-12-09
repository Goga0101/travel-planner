import { LiveDepartureDto } from '../../core/models';
import { fewPerLine, minutesUntil, untilLanding } from './live-arrival.component';

const dep = (line: string, headsign: string, at: string): LiveDepartureDto => ({
  mode: 'BUS', line, headsign, stop: 'Airport', departureTime: at.slice(11, 16), scheduledTime: at.slice(11, 16),
  departureAt: at, realTime: false, cancelled: false, towardStay: false,
});

describe('live arrival board', () => {
  const now = Date.parse('2026-12-09T12:00:00Z');

  it('counts minutes to a departure', () => {
    expect(minutesUntil('2026-12-09T12:07:00Z', now)).toBe(7);
    expect(minutesUntil('2026-12-09T11:59:00Z', now)).toBe(-1);
    expect(minutesUntil(undefined, now)).toBeNull();
  });

  it('says days when the landing is far and hours when close, nothing once landed', () => {
    expect(untilLanding('2026-12-19T12:00:00Z', now)).toEqual({ days: 10 });
    expect(untilLanding('2026-12-09T14:30:00Z', now)).toEqual({ hours: 2, minutes: 30 });
    expect(untilLanding('2026-12-09T11:00:00Z', now)).toBeNull();
  });

  it('keeps a few of each line so a frequent shuttle does not fill the board', () => {
    const list = [
      dep('VAL', 'T2', '2026-12-09T12:01:00Z'), dep('VAL', 'T2', '2026-12-09T12:03:00Z'), dep('VAL', 'T2', '2026-12-09T12:05:00Z'),
      dep('RER B', 'Paris', '2026-12-09T12:06:00Z'),
    ];
    expect(fewPerLine(list, 2).map((d) => d.line)).toEqual(['VAL', 'VAL', 'RER B']);
  });
});
