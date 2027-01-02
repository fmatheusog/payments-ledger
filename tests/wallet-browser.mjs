// Start a fresh local wallet for Chromium; never point mutation tests at an existing service.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { createServer } from 'node:net';
import { fileURLToPath } from 'node:url';
import { docker } from './compose-docker.mjs';

const project = `wallet-browser-${randomUUID()}`;
const compose = ['compose', '-f', 'compose.yaml', '-p', project];
const port = Number(process.env.LEDGER_APP_PORT || '4231');
assert.ok(Number.isInteger(port) && port >= 1 && port <= 65535, 'Expected a valid loopback port');

// The browser may run on Windows while Docker runs in WSL. Reject an existing native listener.
await new Promise((resolve, reject) => {
  const socket = createServer();
  socket.once('error', reject);
  socket.listen({ host: '127.0.0.1', port, exclusive: true }, () => {
    socket.close((error) => error ? reject(error) : resolve());
  });
});

try {
  docker([...compose, 'up', '--build', '--wait', '--wait-timeout', '120']);
  const app = docker([...compose, 'ps', '-q', 'app'], { capture: true });
  const db = docker([...compose, 'ps', '-q', 'db'], { capture: true });
  // Prove the checkout owns the wallet endpoint and its database before allowing any writes.
  for (const container of [app, db]) {
    assert.ok(container);
    assert.equal(docker(['inspect', '--format',
      '{{index .Config.Labels "com.docker.compose.project"}}', container], { capture: true }), project);
  }
  assert.equal(docker(['port', app, '4231/tcp'], { capture: true }), `127.0.0.1:${port}`);

  const web = new URL('../web/', import.meta.url);
  const cli = fileURLToPath(new URL('node_modules/@playwright/test/cli.js', web));
  const result = spawnSync(process.execPath, [cli, 'test'], {
    cwd: fileURLToPath(web),
    env: { ...process.env, LEDGER_BROWSER_ORIGIN: `http://127.0.0.1:${port}` },
    stdio: 'inherit',
  });
  if (result.error) throw result.error;
  assert.equal(result.status, 0, 'The Chromium wallet test suite must pass');
} catch (error) {
  console.error(error);
  process.exitCode = 1;
} finally {
  try {
    docker([...compose, 'ps', '-a']);
  } finally {
    docker([...compose, 'down', '--volumes']);
  }
}
