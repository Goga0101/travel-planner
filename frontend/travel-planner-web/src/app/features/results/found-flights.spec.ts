import { FoundFlightDto } from '../../core/models';
import { bestOrder, isLongWait } from './found-flights.component';

const flight = (id: number, price: number, outMin: number, backMin: number) =>
  ({ index: id, price, outbound: { durationMinutes: outMin, stops: 1 }, inbound: { durationMinutes: backMin, stops: 1 } }) as unknown as FoundFlightDto;

describe('found flights', () => {
  it('orders by price and time together: a cheap trip with a day of waiting comes last', () => {
    const direct = flight(1, 300, 180, 180);
    const oneStop = flight(2, 220, 360, 420);
    const longWait = flight(3, 150, 1320, 540);
    expect(bestOrder([longWait, oneStop, direct]).map((f) => f.index)).toEqual([1, 2, 3]);
  });

  it('flags directions far longer than the quickest to the same city', () => {
    expect(isLongWait(22 * 60, 3 * 60)).toBe(true);
    expect(isLongWait(7 * 60, 3 * 60)).toBe(false);
    expect(isLongWait(undefined, 3 * 60)).toBe(false);
  });
});
