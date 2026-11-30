import { EventEmitter } from 'node:events';
import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { OcrCompanion } from './ocr-companion.js';

const { spawn } = vi.hoisted(() => ({ spawn: vi.fn() }));
vi.mock('node:child_process', () => ({ spawn }));

describe('optional OCR source', () => {
  let directory: string;
  const children: EventEmitter[] = [];

  beforeEach(async () => {
    directory = await mkdtemp(path.join(os.tmpdir(), 'aacpipe-ocr-'));
    children.length = 0;
    spawn.mockReset();
    spawn.mockImplementation((_executable: string, args: string[]) => {
      const child = new EventEmitter();
      children.push(child);
      queueMicrotask(() => {
        child.emit('spawn');
        if (args.includes('--quit')) {
          for (const active of children) active.emit('exit', 0);
        }
      });
      return child;
    });
  });

  afterEach(async () => {
    await rm(directory, { recursive: true, force: true });
  });

  it('is off by default; enabling is remembered and relaunches in the background', async () => {
    const report = vi.fn();
    const source = new OcrCompanion('ocr.exe', directory, report);
    await source.initialize();
    expect(source.enabled).toBe(false);
    expect(spawn).not.toHaveBeenCalled();

    await source.configure();
    expect(source.enabled).toBe(true);
    expect(spawn.mock.calls[0]?.slice(0, 2)).toEqual(['ocr.exe', []]);
    const restored = new OcrCompanion('ocr.exe', directory, report);
    await restored.initialize();
    expect(restored.enabled).toBe(true);
    expect(spawn).toHaveBeenCalledTimes(1);
    await restored.start();
    expect(spawn.mock.calls[1]?.slice(0, 2)).toEqual(['ocr.exe', ['--background']]);
    await restored.configure();
    expect(spawn.mock.calls[2]?.[1]).toEqual([]);
    await restored.setEnabled(false);
    expect(spawn.mock.calls[3]?.[1]).toEqual(['--quit']);
    expect(JSON.parse(await readFile(path.join(directory, 'ocr-source.json'), 'utf8'))).toEqual({
      enabled: false,
    });
    const disabled = new OcrCompanion('ocr.exe', directory, report);
    await disabled.initialize();
    await disabled.start();
    expect(spawn).toHaveBeenCalledTimes(4);
    expect(report).not.toHaveBeenCalled();
  });

  it('surfaces a missing component without recording a successful enable', async () => {
    spawn.mockImplementationOnce(() => {
      const child = new EventEmitter();
      queueMicrotask(() => child.emit('error', new Error('missing')));
      return child;
    });
    const source = new OcrCompanion('missing.exe', directory, vi.fn());
    await expect(source.setEnabled(true)).rejects.toThrow('Reinstall AACpipe');
    expect(source.enabled).toBe(false);
    await expect(readFile(path.join(directory, 'ocr-source.json'))).rejects.toThrow();
  });

  it('reports companion crashes and rejects malformed persisted settings', async () => {
    const report = vi.fn();
    const source = new OcrCompanion('ocr.exe', directory, report);
    await source.setEnabled(true);
    children[0]?.emit('exit', 1);
    expect(report).toHaveBeenCalledWith(expect.stringContaining('stopped unexpectedly'));
    await writeFile(path.join(directory, 'ocr-source.json'), '{"enabled":"yes"}');
    await expect(source.initialize()).rejects.toThrow('Invalid OCR');
  });

  it('can turn off a saved source even if the OCR component is missing', async () => {
    await writeFile(path.join(directory, 'ocr-source.json'), '{"enabled":true}');
    spawn.mockImplementationOnce(() => {
      const child = new EventEmitter();
      queueMicrotask(() => child.emit('error', new Error('missing')));
      return child;
    });
    const source = new OcrCompanion('missing.exe', directory, vi.fn());
    await source.initialize();
    await expect(source.start()).rejects.toThrow('Reinstall');
    await source.setEnabled(false);
    expect(source.enabled).toBe(false);
    expect(spawn).toHaveBeenCalledTimes(1);
  });
});
