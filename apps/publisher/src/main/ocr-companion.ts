import { spawn, type ChildProcess } from 'node:child_process';
import { readFile, mkdir, rename, writeFile } from 'node:fs/promises';
import path from 'node:path';

// Only the opt-in flag lives here. Capture settings stay with the isolated OCR process.
export class OcrCompanion {
  enabled = false;
  private readonly settingsPath: string;
  private active: ChildProcess | undefined;
  private changing = Promise.resolve();
  private started = false;

  constructor(
    private readonly executable: string,
    directory: string,
    private readonly reportError: (message: string) => void,
  ) {
    this.settingsPath = path.join(directory, 'ocr-source.json');
  }

  async initialize(): Promise<void> {
    let text: string;
    try {
      text = await readFile(this.settingsPath, 'utf8');
    } catch (error) {
      if (error instanceof Error && 'code' in error && error.code === 'ENOENT') return;
      throw error;
    }
    const settings: unknown = JSON.parse(text);
    if (
      typeof settings !== 'object' ||
      settings === null ||
      !('enabled' in settings) ||
      typeof settings.enabled !== 'boolean'
    ) {
      throw new Error('Invalid OCR source settings. Open OCR setup to configure it again.');
    }
    this.enabled = settings.enabled;
  }

  async start(): Promise<void> {
    if (this.enabled) await this.launch(['--background']);
  }

  setEnabled(enabled: boolean): Promise<void> {
    const change = this.changing.then(() => this.applyEnabled(enabled));
    // Keep later menu actions usable after a failed action; the caller still receives its rejection.
    this.changing = change.catch(() => undefined);
    return change;
  }

  private async applyEnabled(enabled: boolean): Promise<void> {
    const previous = this.enabled;
    // Reserve the input before spawning OCR; do not allow direct updates to race its first frame.
    if (enabled) this.enabled = true;
    try {
      if (enabled) await this.launch([]);
      else await this.stopRunning();
      await mkdir(path.dirname(this.settingsPath), { recursive: true });
      const temporary = this.settingsPath + '.tmp';
      await writeFile(temporary, JSON.stringify({ enabled }), { mode: 0o600 });
      await rename(temporary, this.settingsPath);
      this.enabled = enabled;
    } catch (error) {
      this.enabled = previous;
      throw error;
    }
  }

  async configure(): Promise<void> {
    await this.setEnabled(true);
  }

  async stop(): Promise<void> {
    await this.changing;
    await this.stopRunning();
  }

  private async stopRunning(): Promise<void> {
    if (!this.enabled || !this.started) return;
    const active = this.active;
    const exited =
      active === undefined
        ? undefined
        : new Promise<void>((resolve, reject) => {
            active.once('exit', () => resolve());
            active.once('error', reject);
          });
    await this.launch(['--quit'], true);
    if (active !== undefined && exited !== undefined) {
      // Also handles disabling during .NET startup, before its command event is ready.
      let timeout: ReturnType<typeof setTimeout> | undefined;
      try {
        await Promise.race([
          exited,
          new Promise<void>((_resolve, reject) => {
            timeout = setTimeout(() => {
              if (!active.kill()) reject(new Error('Could not stop the OCR process.'));
            }, 3000);
          }),
        ]);
      } finally {
        clearTimeout(timeout);
      }
    }
    this.started = false;
  }

  private launch(args: string[], waitForExit = false): Promise<void> {
    return new Promise((resolve, reject) => {
      const child = spawn(this.executable, args, { stdio: 'ignore', windowsHide: true });
      if (!waitForExit && this.active === undefined) this.active = child;
      const timeout = waitForExit
        ? setTimeout(() => {
            child.kill();
            reject(new Error('OCR did not respond to the stop request.'));
          }, 5000)
        : undefined;
      child.once('error', (error) => {
        if (this.active === child) this.active = undefined;
        clearTimeout(timeout);
        reject(
          new Error(
            `Could not start OCR. Reinstall AACpipe with its OCR component. ${error.message}`,
          ),
        );
      });
      child.once('spawn', () => {
        if (!waitForExit) {
          this.started = true;
          resolve();
        }
      });
      child.once('exit', (code) => {
        if (this.active === child) this.active = undefined;
        clearTimeout(timeout);
        if (code !== 0 && !child.killed) {
          if (!waitForExit) this.started = false;
          const message = 'OCR stopped unexpectedly. Open OCR setup or reinstall AACpipe.';
          if (waitForExit) reject(new Error(message));
          else this.reportError(message);
        } else if (waitForExit) resolve();
      });
    });
  }
}
