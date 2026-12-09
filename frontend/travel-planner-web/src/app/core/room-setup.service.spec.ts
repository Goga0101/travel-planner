import { defaultRoomSetup, roomOptions } from './room-setup.service';

describe('room setup', () => {
  it('shares double rooms by default', () => {
    expect(defaultRoomSetup(1)).toEqual({ rooms: 1, guests: 1 });
    expect(defaultRoomSetup(2)).toEqual({ rooms: 1, guests: 2 });
    expect(defaultRoomSetup(3)).toEqual({ rooms: 2, guests: 3 });
  });

  it('offers family, separate and larger rooms where they make sense', () => {
    expect(roomOptions(1).map((o) => o.kind)).toEqual(['single', 'larger']);
    expect(roomOptions(2).map((o) => o.kind)).toEqual(['double', 'separate', 'larger']);
    expect(roomOptions(4)).toEqual([
      { kind: 'double', setup: { rooms: 2, guests: 4 } },
      { kind: 'family', setup: { rooms: 1, guests: 4 } },
      { kind: 'separate', setup: { rooms: 4, guests: 4 } },
      { kind: 'larger', setup: { rooms: 2, guests: 6 } },
    ]);
  });
});
