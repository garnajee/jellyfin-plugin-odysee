// L0.2 (Web): drive the REAL jellyfin-web UI (login as alice, open item detail page, press Play) and record
// which URLs jellyfin-web requests. Secrets: password from env ALICE_PW; every ApiKey/api_key/Token is masked.
// Usage (via tests/l0/web.sh): node web-l02.js <chromium|chromium-spoof|firefox|webkit> <itemId> [seekAfterSec] [seekToSec]
//  - chromium       = Chrome for Testing 1254. It DOES decode H.264 (tests/l0/codec.sh: canPlayType "probably").
//  - chromium-spoof = same, with canPlayType/isTypeSupported forced for avc1/mp4a (used for the first L0.2 runs;
//                     turned out unnecessary). The PlaybackInfo body is always checked for an mp4/h264 profile.
//  - firefox        = Playwright Firefox (FIREFOX_PATH); webkit = Playwright WebKit (not run in L0).
const { chromium, webkit } = require('playwright');

const [engine, itemId, seekAfterArg, seekToArg] = process.argv.slice(2);
const seekAfter = seekAfterArg ? Number(seekAfterArg) : 0;
const seekTo = seekToArg ? Number(seekToArg) : 3000;
const BASE = 'http://127.0.0.1:8096';
const CHROME = process.env.CHROME_PATH;
const t0 = Date.now();
const ts = () => ((Date.now() - t0) / 1000).toFixed(1).padStart(7) + 's';
const mask = (u) => u.replace(/(ApiKey|api_key|Token|X-Emby-Token)=([^&"\s]+)/gi, '$1=***').replace(/rss_sig=[^&]+/g, 'rss_sig=***');
const interesting = /PlaybackInfo|\/Videos\/|\/Odysee\/|\/Sessions\/Playing|master\.m3u8|\/Audio\/|universal|Subtitles|Trickplay|Attachments/;
const out = [];
const log = (s) => { const l = `${ts()} ${s}`; out.push(l); console.log(l); };
let phase = 'login';

(async () => {
  const browser = engine === 'webkit'
    ? await webkit.launch({ headless: true })
    : engine === 'firefox'
      ? await require('playwright').firefox.launch({ headless: true, executablePath: process.env.FIREFOX_PATH || undefined })
      : await chromium.launch({ headless: true, executablePath: CHROME });
  const context = await browser.newContext({ viewport: { width: 1280, height: 800 } });
  if (engine === 'chromium-spoof') {
    await context.addInitScript(() => {
      const ok = (t) => /avc1|mp4a|video\/mp4|audio\/mp4|audio\/aac/i.test(String(t));
      const orig = HTMLMediaElement.prototype.canPlayType;
      HTMLMediaElement.prototype.canPlayType = function (t) { return ok(t) ? 'probably' : orig.call(this, t); };
      if (window.MediaSource) {
        const o2 = MediaSource.isTypeSupported.bind(MediaSource);
        MediaSource.isTypeSupported = (t) => ok(t) || o2(t);
      }
    });
  }
  const page = await context.newPage();
  page.on('request', (req) => {
    const u = req.url();
    if (!interesting.test(u)) return;
    let extra = '';
    if (/PlaybackInfo/.test(u) && req.method() === 'POST') {
      try {
        const body = JSON.parse(req.postData() || '{}');
        const dp = (body.DeviceProfile?.DirectPlayProfiles || []).filter((p) => p.Type === 'Video');
        const mp4h264 = dp.some((p) => /mp4/.test(p.Container || '') && /h264/.test(p.VideoCodec || ''));
        extra = ` body: EnableDirectPlay=${body.EnableDirectPlay} EnableDirectStream=${body.EnableDirectStream} EnableTranscoding=${body.EnableTranscoding} AutoOpenLiveStream=${body.AutoOpenLiveStream} StartTimeTicks=${body.StartTimeTicks} profileHasMp4H264=${mp4h264} videoDirectPlayProfiles=${JSON.stringify(dp.map((p) => [p.Container, p.VideoCodec]))}`;
      } catch (e) { extra = ' body: (unparsed)'; }
    }
    const range = req.headers()['range'] ? ` Range=${req.headers()['range']}` : '';
    log(`[${phase}] REQ ${req.method()} ${mask(u)}${range}${extra}`);
  });
  page.on('response', async (res) => {
    const u = res.url();
    if (!interesting.test(u)) return;
    let extra = '';
    if (/PlaybackInfo/.test(u)) {
      try {
        const j = await res.json();
        extra = ' ' + JSON.stringify({ ErrorCode: j.ErrorCode, S: (j.MediaSources || []).map((s) => ({ Id: s.Id, DP: s.SupportsDirectPlay, DS: s.SupportsDirectStream, TC: s.SupportsTranscoding, Path: s.Path, IsRemote: s.IsRemote, TUrl: s.TranscodingUrl })) });
      } catch (e) { /* ignore */ }
    }
    const cr = res.headers()['content-range'] ? ` Content-Range=${res.headers()['content-range']}` : '';
    log(`[${phase}] RES ${res.status()} ${mask(u)}${cr}${extra}`);
  });
  page.on('console', (m) => { if (/error|playback|Playback/i.test(m.text())) log(`[${phase}] console.${m.type()}: ${mask(m.text()).slice(0, 300)}`); });

  // Login through the real form.
  await page.goto(`${BASE}/web/#/login`, { waitUntil: 'domcontentloaded' });
  await page.waitForSelector('#loginPage', { timeout: 30000 });
  await page.waitForTimeout(2000);
  if (!(await page.locator('#txtManualName').isVisible())) {
    await page.locator('.btnManual').first().click();
  }
  await page.fill('#txtManualName', 'alice');
  await page.fill('#txtManualPassword', process.env.ALICE_PW || '');
  await page.locator('.manualLoginForm button[type=submit]').first().click();
  await page.waitForTimeout(5000);
  log(`[login] url after login: ${page.url()}`);

  phase = 'detail';
  await page.goto(`${BASE}/web/#/details?id=${itemId}`, { waitUntil: 'domcontentloaded' });
  await page.waitForTimeout(8000);
  const playBtn = page.locator('.btnPlay:visible, button[data-action="resume"]:visible, button[data-action="play"]:visible').first();
  log(`[detail] play button visible: ${await playBtn.isVisible().catch(() => false)}`);
  await page.screenshot({ path: `/tmp/l0-${engine}-detail.png` });

  phase = 'play';
  await playBtn.click();
  await page.waitForTimeout(20000);
  const state = async () => page.evaluate(() => {
    const v = document.querySelector('video');
    if (!v) return { video: false };
    return { video: true, src: v.currentSrc, readyState: v.readyState, paused: v.paused, t: v.currentTime, dur: v.duration, err: v.error ? v.error.code : null };
  });
  let s = await state();
  if (s.src) s.src = mask(s.src);
  log(`[play] video state: ${JSON.stringify(s)}`);
  const dialog = await page.evaluate(() => Array.from(document.querySelectorAll('.dialogContainer, .toast, .alertText, .dialog')).map((e) => e.innerText.trim()).filter(Boolean).join(' | '));
  log(`[play] visible dialog/toast text: ${JSON.stringify(dialog)}`);
  await page.screenshot({ path: `/tmp/l0-${engine}-play.png` });

  if (seekAfter > 0 && s.video) {
    await page.evaluate(() => document.querySelector('video').pause());
    phase = 'paused';
    log(`[paused] waiting ${seekAfter}s before seeking to ${seekTo}s`);
    await page.waitForTimeout(seekAfter * 1000);
    phase = 'seek';
    await page.evaluate((to) => { const v = document.querySelector('video'); v.currentTime = to; return v.play(); }, seekTo).catch((e) => log(`[seek] play() rejected: ${e}`));
    await page.waitForTimeout(20000);
    s = await state();
    if (s.src) s.src = mask(s.src);
    log(`[seek] video state: ${JSON.stringify(s)}`);
  }
  await browser.close();
  require('fs').writeFileSync(`/tmp/l0-web-${engine}.log`, out.join('\n') + '\n');
})().catch((e) => { console.error('FAILED', e); process.exit(1); });
