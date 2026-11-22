// L0.2 side check: does Chrome for Testing (Playwright chromium-1254) report H.264/AAC support WITHOUT spoofing?
const { chromium } = require('playwright');
(async () => {
  const b = await chromium.launch({ headless: true, executablePath: process.env.CHROME_PATH });
  const p = await b.newPage();
  const r = await p.evaluate(() => {
    const v = document.createElement('video');
    return {
      ua: navigator.userAgent,
      h264: v.canPlayType('video/mp4; codecs="avc1.42E01E, mp4a.40.2"'),
      h264high: v.canPlayType('video/mp4; codecs="avc1.640028"'),
      mseH264: window.MediaSource ? MediaSource.isTypeSupported('video/mp4; codecs="avc1.42E01E"') : null,
      vp9: v.canPlayType('video/webm; codecs="vp9"'),
    };
  });
  console.log(JSON.stringify(r));
  await b.close();
})();
