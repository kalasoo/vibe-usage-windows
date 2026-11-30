// Render the frozen production frontend in Edge with the same backend replies
// and clock as --test-demo=classic. Fulfill every resource from the local build.
const fs = require("node:fs");
const path = require("node:path");
const { chromium } = require("playwright-core");
const fixture = require("./classic-fixture.json");

async function capture() {
  const out = process.argv[2];
  fs.mkdirSync(out, { recursive: true });
  const browser = await chromium.launch({ channel: process.argv[3] ?? "msedge" });
  try {
    for (const scale of [1, 1.5, 2]) {
      const page = await browser.newPage({ viewport: { width: 520, height: 620 }, deviceScaleFactor: scale, timezoneId: "UTC", locale: "zh-CN" });
      await page.clock.setFixedTime(new Date(fixture.now));
      await page.route("**/*", async route => {
        const url = new URL(route.request().url());
        if (url.hostname !== "panel.invalid") return route.abort();
        const resource = url.pathname === "/" ? "index.html" : url.pathname.slice(1);
        await route.fulfill({ path: path.join("dist", resource) });
      });
      await page.addInitScript(data => {
        const enabled = data.get_rate_limits.map(q => q.provider);
        const replies = {
          ...data,
          get_app_status: { configured: true, apiUrl: "https://example.invalid", hostname: "demo", isDev: false },
          get_settings: { selectedQuotaProductIds: enabled, quotaProductOrder: enabled, quotaSelectionInitialized: true, zCodeQuotaRegion: "bigModel" },
          get_sync_state: { status: "idle", lastSyncAt: Date.parse(data.now) - 26 * 60000 },
          get_zcode_credential_status: { bigModelConfigured: false, zAiConfigured: false },
        };
        let callback = 0;
        window.__TAURI_INTERNALS__ = {
          metadata: { currentWindow: { label: "popover" } },
          transformCallback: () => ++callback,
          invoke: async command => replies[command] ?? null,
        };
        window.__TAURI_EVENT_PLUGIN_INTERNALS__ = { unregisterListener() {} };
      }, fixture);
      await page.goto("https://panel.invalid/");
      await page.getByText("909.5K", { exact: true }).first().waitFor();
      await page.evaluate(() => document.fonts.ready);
      const prefix = path.join(out, String(scale * 100));
      await page.screenshot({ path: prefix + "-tauri-classic.png" });
      await page.getByText("项目分布", { exact: true }).evaluate(el => {
        const scroller = el.closest(".overflow-y-auto");
        scroller.scrollTop = scroller.scrollHeight;
      });
      await page.screenshot({ path: prefix + "-tauri-classic-end.png" });
      await page.close();
    }
  } finally {
    await browser.close();
  }
}

capture().catch(error => { console.error(error); process.exitCode = 1; });
