// Simulates Odysee's signed-URL expiry to see whether Chromium's media loader re-requests
// the stable URL (plugin endpoint) or reuses the post-redirect URL when seeking.
const http = require('http');
const fs = require('fs');
const { chromium } = require('playwright');

const FILE = __dirname + '/test.webm';
const SIZE = fs.statSync(FILE).size;
const TTL_MS = 20000;
const THROTTLE_BPS = 400 * 1024;
const PORT = 18765;
const log = [];
const t0 = Date.now();
const ts = () => ((Date.now() - t0) / 1000).toFixed(1) + 's';

function serveRange(req, res) {
  const m = /bytes=(\d+)-(\d*)/.exec(req.headers.range || '');
  const start = m ? +m[1] : 0;
  const end = m && m[2] ? +m[2] : SIZE - 1;
  res.writeHead(m ? 206 : 200, {
    'Content-Type': 'video/webm', 'Accept-Ranges': 'bytes', 'Content-Length': end - start + 1,
    ...(m ? { 'Content-Range': `bytes ${start}-${end}/${SIZE}` } : {}),
  });
  const stream = fs.createReadStream(FILE, { start, end, highWaterMark: 64 * 1024 });
  stream.on('data', chunk => { stream.pause(); res.write(chunk); setTimeout(() => stream.resume(), chunk.length / THROTTLE_BPS * 1000); });
  stream.on('end', () => res.end());
  res.on('close', () => stream.destroy());
}

const server = http.createServer((req, res) => {
  const u = new URL(req.url, `http://127.0.0.1:${PORT}`);
  if (u.pathname === '/') { res.writeHead(200, { 'Content-Type': 'text/html' }); return res.end(`<video id=v src="/stable" muted preload=auto></video>`); }
  if (u.pathname === '/stable') {
    log.push(`${ts()} STABLE  range=${req.headers.range} -> 302`);
    res.writeHead(302, { Location: `/signed?t=${Date.now()}` }); return res.end();
  }
  if (u.pathname === '/signed') {
    const age = Date.now() - +u.searchParams.get('t');
    const expired = age > TTL_MS;
    log.push(`${ts()} SIGNED  age=${(age / 1000).toFixed(1)}s range=${req.headers.range} -> ${expired ? 403 : 206}`);
    if (expired) { res.writeHead(403); return res.end(); }
    return serveRange(req, res);
  }
  res.writeHead(404); res.end();
});

(async () => {
  await new Promise(r => server.listen(PORT, '127.0.0.1', r));
  const browser = await chromium.launch({ executablePath: process.argv[2] });
  const page = await browser.newPage();
  await page.goto(`http://127.0.0.1:${PORT}/`);
  await page.evaluate(() => { const v = document.getElementById('v'); window.errs = []; v.onerror = () => errs.push(v.error && v.error.code); return v.play(); });
  await page.waitForTimeout(30000); // > TTL: initial signed URL now expired
  const before = await page.evaluate(() => ({ t: v.currentTime, buf: v.buffered.length ? v.buffered.end(v.buffered.length - 1) : 0 }));
  await page.evaluate(() => { v.currentTime = 280; });
  await page.waitForTimeout(8000);
  const after = await page.evaluate(() => ({ t: v.currentTime, readyState: v.readyState, paused: v.paused, errs: window.errs, err: v.error && v.error.code }));
  console.log(log.join('\n'));
  console.log('before seek:', JSON.stringify(before));
  console.log('after seek to 280s:', JSON.stringify(after));
  await browser.close(); server.close();
})();
