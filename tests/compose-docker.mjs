// Shared Docker CLI bridge for isolated Compose tests.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const checkout = fileURLToPath(new URL('../', import.meta.url));

// Use WSL Docker on Windows and the native CLI on Linux. Keep settings and session data out of logs.
export function docker(args, { capture = false } = {}) {
  const portOverrides = ['LEDGER_APP_PORT', 'LEDGER_DB_PORT']
    .filter((name) => process.env[name])
    .map((name) => `${name}=${process.env[name]}`);
  const command = process.platform === 'win32'
    ? ['wsl', '--', 'env', ...portOverrides, 'docker', ...args]
    : ['docker', ...args];
  const result = spawnSync(command[0], command.slice(1), {
    cwd: checkout,
    encoding: 'utf8',
    stdio: capture ? ['ignore', 'pipe', 'inherit'] : 'inherit',
  });
  if (result.error) throw result.error;
  assert.equal(result.status, 0, `Docker ${args[0]} must exit successfully`);
  return result.stdout?.trim();
}
