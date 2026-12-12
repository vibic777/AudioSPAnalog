import assert from 'node:assert/strict';
import http from 'node:http';

const base = process.env.AUDIOSP_TEST_URL || 'http://127.0.0.1:18787';
const request = async (path, options = {}) => {
  const response = await fetch(base + path, { signal: AbortSignal.timeout(15000), ...options });
  const text = await response.text();
  let data;
  try { data = JSON.parse(text); } catch { data = text; }
  return { response, data };
};
const raw = (path, headers) => new Promise((resolve, reject) => {
  const target = new URL(base);
  const req = http.get({ hostname: target.hostname, port: target.port, path, headers }, response => {
    response.resume();
    response.on('end', () => resolve(response.statusCode));
  });
  req.setTimeout(15000, () => req.destroy(new Error('HTTP timeout')));
  req.on('error', reject);
});
let passed = 0;
const check = async (name, fn) => { await fn(); passed++; console.log('PASS ' + name); };
const { response, data: initial } = await request('/api/status');
assert.equal(response.status, 200);
assert.equal(initial.status.running, false, 'Use an isolated stopped test server.');
const headers = { 'Content-Type': 'application/json', 'X-AudioSP-Token': initial.token };
const put = settings => request('/api/settings', { method: 'PUT', headers, body: JSON.stringify(settings) });

try {
  await check('status and security headers', () => {
    assert.equal(initial.token.length, 64);
    assert.equal(response.headers.get('cache-control'), 'no-store');
    assert.equal(response.headers.get('x-content-type-options'), 'nosniff');
    assert.match(response.headers.get('content-security-policy'), /frame-ancestors 'none'/);
    assert.equal(response.headers.get('server'), null);
  });
  await check('web assets served', async () => {
    for (const path of ['/', '/app.js', '/style.css']) assert.equal((await request(path)).response.status, 200);
  });
  await check('DNS rebinding host blocked', async () => {
    assert.equal(await raw('/api/status', { Host: 'attacker.invalid' }), 403);
  });
  await check('foreign origins and opaque origins blocked', async () => {
    for (const origin of ['https://attacker.invalid', 'null', 'http://localhost:12345']) {
      const result = await request('/api/status', { headers: { Origin: origin } });
      assert.equal(result.response.status, 403);
    }
  });
  await check('cross-site fetch blocked', async () => {
    assert.equal(await raw('/api/status', { 'Sec-Fetch-Site': 'cross-site' }), 403);
  });
  await check('mutations require session token', async () => {
    assert.equal((await request('/api/start', { method: 'POST' })).response.status, 403);
    assert.equal((await request('/api/stop', { method: 'POST', headers: { 'X-AudioSP-Token': 'wrong' } })).response.status, 403);
    assert.equal((await request('/api/settings', { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(initial.settings) })).response.status, 403);
  });
  await check('unsupported body type rejected', async () => {
    const result = await request('/api/settings', { method: 'PUT', headers: { 'Content-Type': 'text/plain', 'X-AudioSP-Token': initial.token }, body: '{}' });
    assert.equal(result.response.status, 415);
  });
  await check('settings validation rejects invalid values without mutation', async () => {
    for (const patch of [{ sampleRate: 0 }, { bits: 24 }, { outputFolder: '' }, { outputFolder: null },
      { mode: 'unknown' }, { format: 'AAC' }, { thresholdDb: 1 }, { silenceSeconds: -1 },
      { preRollMs: 10001 }, { maxFileMinutes: 1441 }, { mp3BitrateKbps: 321 }, { deviceId: null }]) {
      const result = await put({ ...initial.settings, ...patch });
      assert.equal(result.response.status, 400, JSON.stringify(patch));
    }
    assert.deepEqual((await request('/api/status')).data.settings, initial.settings);
  });
  await check('malformed JSON rejected', async () => {
    assert.equal((await request('/api/settings', { method: 'PUT', headers, body: '{' })).response.status, 400);
  });
  await check('oversized settings body rejected', async () => {
    assert.equal((await request('/api/settings', { method: 'PUT', headers, body: JSON.stringify({ ...initial.settings, deviceId: 'a'.repeat(20000) }) })).response.status, 413);
  });
  await check('valid settings round-trip', async () => {
    const settings = { ...initial.settings, thresholdDb: -46, mode: 'interval', sampleRate: 48000, mp3BitrateKbps: 192 };
    assert.equal((await put(settings)).response.status, 200);
    assert.deepEqual((await request('/api/status')).data.settings, settings);
  });
  await check('stop is idempotent and returns JSON', async () => {
    for (let i = 0; i < 2; i++) {
      const result = await request('/api/stop', { method: 'POST', headers });
      assert.equal(result.response.status, 200);
      assert.equal(result.data.running, false);
    }
  });
  await check('archive rejects paths and unknown types', async () => {
    for (const name of ['..%5Cconfig.json.wav', '..%2Fconfig.json.wav', 'C%3Aconfig.wav', 'config.json', 'audio.wav.part']) {
      const status = await raw('/api/recordings/' + name, {});
      assert.ok(status === 400 || status === 404, name + ': ' + status);
    }
    assert.equal((await request('/api/recordings/missing-test-file.wav')).response.status, 404);
  });
  await check('archive only returns finalized media with local URLs', async () => {
    const { response, data } = await request('/api/recordings');
    assert.equal(response.status, 200);
    assert.ok(Array.isArray(data.files));
    assert.ok(data.files.length <= 200);
    for (const file of data.files) {
      assert.match(file.name, /\.(wav|mp3)$/i);
      assert.equal(file.url, '/api/recordings/' + encodeURIComponent(file.name));
    }
    if (data.files.length) {
      const media = await fetch(base + data.files[0].url, { headers: { Range: 'bytes=0-43' } });
      assert.equal(media.status, 206);
      assert.equal((await media.arrayBuffer()).byteLength, 44);
    }
  });
} finally {
  const restored = await put(initial.settings);
  assert.equal(restored.response.status, 200, 'Restore test settings');
}
console.log(`${passed} HTTP smoke checks passed.`);
