import { describe, expect, it } from 'vitest';
import { formatBytes } from '../formatBytes';

describe('formatBytes', () => {
  it('formats sizes in 1024 steps', () => {
    expect(formatBytes(512)).toBe('512 B');
    expect(formatBytes(1536)).toBe('1.5 KB');
    expect(formatBytes(1288490189)).toBe('1.2 GB');
  });

  it('shows 0 B for missing or bad input', () => {
    for (const bad of [0, -1, NaN, Infinity, undefined as unknown as number]) {
      expect(formatBytes(bad)).toBe('0 B');
    }
  });

  it('stays on TB past the last unit', () => {
    expect(formatBytes(1024 ** 5)).toBe('1024 TB');
  });
});
