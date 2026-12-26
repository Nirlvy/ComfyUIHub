// A manual UI driver for the disposable desktop fixtures. There is no prompt API or automatic run step.
const {chromium} = require("playwright");
const fs = require("node:fs"), path = require("node:path");
const mode = process.argv[2];
if (!["home-resume", "home-review"].includes(mode)) throw Error("Use a dedicated fixture");
const root = path.resolve("build/checks", mode);
const command = path.join(root,"browser.in"), response = path.join(root,"browser.out");
const wait = ms=>new Promise(resolve=>setTimeout(resolve,ms));
async function main() {
  const browser = await chromium.launch({channel:"msedge", headless:true, args:["--disable-background-networking","--no-proxy-server","--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1"]});
  try {
    const context = await browser.newContext({locale:"en-US", viewport:{width:1220,height:780},serviceWorkers:"block"});
    let origin, promptId = "", last=Date.now(), openedFile="";
    await context.route("**/*",route=>new URL(route.request().url()).origin===origin?route.continue():route.abort());
    await context.routeWebSocket("**/*",socket=>{
      if (origin && new URL(socket.url()).origin===origin.replace("http:","ws:")) socket.connectToServer();
      else socket.close();
    });
    const page = await context.newPage();
    page.setDefaultTimeout(6000);
    page.on("response",async res=>{
      const url = new URL(res.url());
      if (url.pathname.endsWith("/prompt") && res.request().method()==="POST") {
        const data = await res.json().catch(()=>({}));
        if (data.prompt_id) promptId=data.prompt_id;
      }
      if (res.ok() && res.request().method()==="GET" && decodeURIComponent(url.pathname).includes("/userdata/workflows/"))
        openedFile=decodeURIComponent(url.pathname.split("/userdata/")[1]);
    });
    async function capture(note=""){
      await wait(560);
      const name=mode+"-page-"+Date.now();
      await page.screenshot({path:"build/screenshots/"+name+".png"});
      fs.writeFileSync(response+".tmp",[name, page.url(),openedFile,promptId,note].join("\n"));
      fs.renameSync(response+".tmp",response);
    }
    await capture();
    while(Date.now()-last<2100000) {
      if(!fs.existsSync(command)){await wait(160);continue;}
      const line=fs.readFileSync(command,"utf8").trim();
      fs.unlinkSync(command);
      last=Date.now();
      if(line==="exit") break;
      const [action,...rest]=line.split(" ");
      let note="";
      try {
        if(action==="open") {
          const address = fs.readFileSync(path.join(root,"window.out"),"utf8").split(/\r?\n/)[2];
          if(!/^http:\/\/127\.0\.0\.1:\d+$/.test(address)) throw Error("Open ComfyUI in the desktop window first");
          origin=address;
          await page.goto(origin,{timeout:35000});
          await page.locator("canvas#graph-canvas, canvas.lgraphcanvas, .graph-canvas canvas").first().waitFor({state:"visible",timeout:25000});
        } else if(action==="click") await page.mouse.click(Number(rest[0]), Number(rest[1]),{clickCount: Number(rest[2]||1)});
        else if(action==="key") await page.keyboard.press(rest[0]);
        else if(action==="type") await page.keyboard.insertText(rest.join(" "));
        else if(action==="text") await page.getByText(rest.join(" "),{exact:true}).first().click();
        else if(action==="file" && /^(Harbor|Citrus)$/.test(rest[0])) {
          const choice=page.waitForEvent("filechooser");
          await page.keyboard.press("Control+o");
          await (await choice).setFiles(path.resolve("tests/fixtures/resume",rest[0],"Swatch.json"));
        } else if(action!=="screen") throw Error("Use open, screen, key, type, text, click, file or exit");
      } catch(e) { note=e.message.slice(0,350); }
      await capture(note);
    }
  } finally {await browser.close()}
}
main().catch(e=>{console.error(e);process.exitCode=1});
