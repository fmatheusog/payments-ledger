// Exercise the actual Compose images and database volume used by a clean checkout.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';

// A disposable project owns every container and volume that the test can remove.
const project = `ledger-smoke-${randomUUID()}`;
const port = process.env.LEDGER_APP_PORT || '4231';
const origin = `http://127.0.0.1:${port}`;
const compose = ['compose', '-p', project];

// Use WSL Docker on Windows and the native CLI on Linux. Keep settings and session data out of logs.
function docker(args, { capture = false } = {}) {
  const portOverrides = ['LEDGER_APP_PORT', 'LEDGER_DB_PORT']
    .filter((name) => process.env[name])
    .map((name) => `${name}=${process.env[name]}`);
  const command = process.platform === 'win32'
    ? ['wsl', '--', 'env', ...portOverrides, 'docker', ...args]
    : ['docker', ...args];
  const result = spawnSync(command[0], command.slice(1), {
    encoding: 'utf8',
    stdio: capture ? ['ignore', 'pipe', 'inherit'] : 'inherit',
  });
  if (result.error) throw result.error;
  assert.equal(result.status, 0, `Docker ${args[0]} must exit successfully`);
  return result.stdout?.trim();
}

// Make HTTP failures explicit and bound all requests, including a stalled test endpoint.
async function request(path, status, { actor, cookie, body, idempotencyKey } = {}) {
  const headers = {};
  if (actor) headers['Expected-Actor'] = actor;
  if (idempotencyKey) headers['Idempotency-Key'] = idempotencyKey;
  if (cookie) headers.Cookie = cookie;
  if (body) {
    headers.Origin = origin;
    headers['Content-Type'] = 'application/json';
  }
  const result = await fetch(origin + path, {
    method: body ? 'POST' : 'GET',
    body: body ? JSON.stringify(body) : undefined,
    headers,
    redirect: 'manual',
    signal: AbortSignal.timeout(10_000),
  });
  assert.equal(result.status, status, path);
  return result;
}

// Acquire a fresh cookie for each user because the API keeps its session keys in memory.
async function signIn(actor) {
  const response = await request('/api/v1/session', 200, { body: { actor } });
  const cookie = response.headers.get('set-cookie')?.split(';', 1)[0];
  assert.ok(cookie?.startsWith('PaymentsLedger.Session='), 'The demo should issue a session cookie');
  return { actor, cookie };
}

// Compare the balances from both sides without treating a transfer response as the source of truth.
async function balances(alba, bento, expected) {
  const values = await Promise.all([alba, bento].map(async (session) =>
    (await (await request('/api/v1/account', 200, session)).json()).balanceCents));
  assert.deepEqual(values, expected);
}

try {
  docker([...compose, 'up', '--build', '--wait', '--wait-timeout', '120']);
  docker([...compose, 'exec', '-T', 'app', 'dotnet', 'PaymentsLedger.Api.dll', '--check-business-date']);
  const container = docker([...compose, 'ps', '-q', 'app'], { capture: true });
  assert.ok(container, 'The Compose project must have an app container');
  assert.equal(docker(['inspect', '--format',
    '{{.HostConfig.Privileged}} {{.HostConfig.ReadonlyRootfs}} {{.HostConfig.CapDrop}} {{.HostConfig.SecurityOpt}}', container],
  { capture: true }), 'false true [ALL] [no-new-privileges:true]');
  // Test the effective UID and the absence of privileged credentials without printing them.
  docker([...compose, 'exec', '-T', 'app', 'sh', '-ec',
    'test "$(id -u)" -ne 0 && test -z "${LEDGER_OWNER_PASSWORD+x}${LEDGER_ADMIN_PASSWORD+x}${POSTGRES_PASSWORD+x}"']);

  const home = await (await request('/', 200)).text();
  const asset = home.match(/<script[^>]+src="(\/assets\/[^"]+\.js)"/)?.[1];
  assert.ok(asset, 'The home must point at a built wallet script');
  await (await request(asset, 200)).arrayBuffer();
  let [alba, bento] = await Promise.all([signIn('alba'), signIn('bento')]);
  await balances(alba, bento, [50_000, 42_000]);

  const body = { receiverCode: 'bento', amountCents: 1_250, description: 'Compose persistence check' };
  const response = await request('/api/v1/transfers', 201, { ...alba, body, idempotencyKey: randomUUID() });
  const location = response.headers.get('location');
  const receipt = await response.json();
  assert.equal(location, `/api/v1/transactions/${receipt.id}`);
  assert.equal(receipt.kind, 'transfer');
  assert.equal(receipt.description, body.description);
  assert.equal(receipt.entry.amountCents, -1_250);
  await balances(alba, bento, [48_750, 43_250]);

  // Recreate every service and retain the named volume. Setup must neither reseed nor lose deposits.
  docker([...compose, 'down']);
  docker([...compose, 'up', '--wait', '--wait-timeout', '120']);
  [alba, bento] = await Promise.all([signIn('alba'), signIn('bento')]);
  await balances(alba, bento, [48_750, 43_250]);
  assert.deepEqual(await (await request(location, 200, alba)).json(), receipt);
  console.log('Compose smoke passed: wallet asset, local business dates, transfer, balances and receipt after recreation.');
} catch (error) {
  // Report the original failure before cleanup, which can also fail independently.
  console.error(error);
  process.exitCode = 1;
} finally {
  // Retain diagnostic output on the CI runner, then remove only this test's disposable volume.
  try {
    docker([...compose, 'ps', '-a']);
  } finally {
    docker([...compose, 'down', '--volumes']);
  }
}
