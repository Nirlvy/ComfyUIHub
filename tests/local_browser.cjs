// Debug-only WPF companion. One disposable Edge context, one tab, no non-local requests.
const { chromium } = require("playwright");
const { createInterface } = require("node:readline");
const assert = require("node:assert/strict");

async function check() {
  const input = createInterface({ input: process.stdin });
  let browser, context, page, origin;
  try {
    for await (const line of input) {
      const [action, target] = line.split(" ");
      assert.match(target, /^http:\/\/127\.0\.0\.1:\d+$/);
      if (action === "open") {
        assert(!browser);
        browser = await chromium.launch({ channel: "msedge", headless: true,
          args: ["--disable-background-networking", "--no-proxy-server",
            "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1"] });
        context = await browser.newContext({ serviceWorkers: "block" });
        await context.route("**/*", route => new URL(route.request().url()).origin === origin
          ? route.continue() : route.abort());
        await context.routeWebSocket("**/*", ws => {
          if (new URL(ws.url()).origin === origin.replace("http:", "ws:")) ws.connectToServer();
          else ws.close();
        });
        page = await context.newPage();
        page.setDefaultTimeout(22000);
      } else if (action === "reload") {
        assert.equal(target, origin);
      } else {
        assert.equal(action, "replace");
        assert.notEqual(target, origin);
      }
      origin = target;
      const response = action === "reload" ? await page.reload() : await page.goto(target);
      assert.equal(response?.status(), 200);
      await page.locator("canvas#graph-canvas, canvas.lgraphcanvas, .graph-canvas canvas").first()
        .waitFor({ state: "visible" });
      assert.equal(new URL(page.url()).origin, origin);
      assert.equal(context.pages().length, 1);
      console.log("ready " + action);
    }
  } catch (error) {
    console.log("failed " + error.message.split("\n")[0]);
    process.exitCode = 1;
  } finally {
    input.close();
    await browser?.close();
  }
}
check();
