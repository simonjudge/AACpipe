import { spawnSync } from 'node:child_process';
import { createRequire } from 'node:module';

const require = createRequire(import.meta.url);
const env = { ...process.env, CSC_IDENTITY_AUTO_DISCOVERY: 'false' };
delete env.CSC_LINK;
delete env.WIN_CSC_LINK;

const result = spawnSync(
  process.execPath,
  [require.resolve('electron-builder/cli.js'), '--win', 'nsis', '--publish', 'never'],
  {
    env,
    stdio: 'inherit',
  },
);
if (result.error) throw result.error;
if (result.signal) throw new Error(`electron-builder terminated by ${result.signal}`);
if (result.status === null) throw new Error('electron-builder did not report an exit status');
process.exitCode = result.status;
