import assert from "node:assert/strict";
import {createInterface} from "node:readline";
import {execFileSync, spawn} from "node:child_process";
import {mkdtempSync, readFileSync} from "node:fs";
import http from "node:http";
import https from "node:https";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import {chromium} from "playwright";

const fixture = mkdtempSync(path.join(os.tmpdir(), "geonode-extension-"));
execFileSync("openssl", ["req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
  "-subj", "/CN=api.ipify.org", "-addext", "subjectAltName=DNS:api.ipify.org",
  "-keyout", path.join(fixture, "key.pem"), "-out", path.join(fixture, "cert.pem")], {stdio: "ignore"});
const cert = readFileSync(path.join(fixture, "cert.pem"));
const key = readFileSync(path.join(fixture, "key.pem"));
const publicKey = execFileSync("openssl", ["x509", "-pubkey", "-noout"], {input: cert});
const spki = execFileSync("openssl", ["dgst", "-sha256", "-binary"], {
  input: execFileSync("openssl", ["pkey", "-pubin", "-outform", "DER"], {input: publicKey})
}).toString("base64");
const servers = [];
async function listen(server) {
  servers.push(server);
  await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
  return server.address().port;
}
const password = crypto.randomUUID();
const expected = "Basic " + Buffer.from("fixture:" + password).toString("base64");
const challenge = 'HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm="fixture"\r\nContent-Length: 0\r\n\r\n';
let context, relay;
try {
  const local = await listen(http.createServer((req, res) => res.end("Start here")));
  let tunnels = 0, assignments = 0, sticky = false;
  const exits = new WeakMap();
  const origin = await listen(https.createServer({key, cert}, (req, res) => {
    if (!exits.has(req.socket)) {
      exits.set(req.socket, sticky ? "192.0.2.10" : "192.0.2." + (10 + assignments % 2));
      assignments++;
    }
    const ip = exits.get(req.socket);
    console.log("Fixture response", {ip, tunnels, assignments});
    res.writeHead(200, {"Content-Type": "application/json", "Cache-Control": "public, max-age=300"});
    res.end(JSON.stringify({ip}));
  }));
  const gateway = http.createServer((req, res) => { res.writeHead(403); res.end(); });
  gateway.on("connect", (req, socket, head) => {
    socket.on("error", () => {});
    if (req.url !== "api.ipify.org:443") return socket.end("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n");
    if (req.headers["proxy-authorization"] !== expected) return socket.end(challenge);
    tunnels++;
    const upstream = net.connect(origin, "127.0.0.1", () => {
      socket.write("HTTP/1.1 200 Connection established\r\n\r\n");
      if (head.length) upstream.write(head);
      socket.pipe(upstream).pipe(socket);
    });
    upstream.on("error", () => socket.destroy());
    socket.on("close", () => upstream.destroy());
  });
  const upstreamPort = await listen(gateway);
  relay = spawn("dotnet", ["tests/extension/relay/bin/Release/net8.0/Relay.dll", String(upstreamPort)],
    {stdio: ["pipe", "pipe", "inherit"]});
  relay.stdin.write(password + "\n");
  const reader = createInterface({input: relay.stdout});
  const relayPort = (await reader[Symbol.asyncIterator]().next()).value;
  assert.ok(Number(relayPort) > 0);
  const extension = path.resolve("extension");
  context = await chromium.launchPersistentContext(path.join(fixture, "profile"), {
    channel: "chromium", headless: true,
    args: [`--disable-extensions-except=${extension}`, `--load-extension=${extension}`,
      `--ignore-certificate-errors-spki-list=${spki}`, "--disable-background-networking", `--proxy-server=http://127.0.0.1:${relayPort}`]
  });
  const worker = context.serviceWorkers()[0] || await context.waitForEvent("serviceworker");
  const page = await context.newPage();
  const seedUrl = `http://127.0.0.1:${local}/`;
  await page.goto(seedUrl);
  const ui = await context.newPage();
  await ui.goto(new URL("popup.html", worker.url()).href);
  const tabId = await ui.evaluate(async url => (await chrome.tabs.query({})).find(tab => tab.url === url).id, seedUrl);
  async function action(type, data = {}) {
    const result = await ui.evaluate(message => chrome.runtime.sendMessage(message), {type, ...data});
    assert.ok(result.ok, result.error);
    return result.value;
  }
  async function waitForIP(differentFrom, timeout = 15000) {
    await ui.waitForFunction(previous => {
      const text = document.getElementById("result").textContent;
      return /192\.0\.2\.(10|11)/.test(text) && (!previous || !text.includes(previous));
    }, differentFrom, {timeout}).catch(async error => {
      console.log("Tab result", page.url(), (await page.locator("body").innerText()).slice(0, 300));
      console.log("Manager state", await action("status"));
      throw error;
    });
    const ip = (await ui.locator("#result").innerText()).match(/192\.0\.2\.\d+/)[0];
    assert.ok((await page.locator("body").innerText()).includes(ip), "IP must also appear in the actual browser tab");
    return ip;
  }
  assert.equal(await ui.locator("input").count(), 0, "no account or proxy inputs");
  await action("start", {tabId, mode: "manual"});
  await ui.locator("#verify").click();
  let last = await waitForIP();
  await ui.locator("#rotate").click();
  last = await waitForIP(last);
  console.log("PASS manual rotation via same upstream port and credentials");
  for (const mode of ["refresh", "3", "60"]) {
    await ui.locator("#mode").selectOption(mode);
    await ui.waitForFunction(async m => (await chrome.storage.session.get("view")).view.mode === m, mode);
    if (mode === "refresh") await page.reload();
    last = await waitForIP(last, mode === "60" ? 80000 : 20000);
    console.log(`PASS ${mode}: real same-tab HTTPS response changed in the same session`);
  }
  await ui.locator("#mode").selectOption("manual");
  await ui.waitForFunction(async () => (await chrome.storage.session.get("view")).view.mode === "manual");
  sticky = true;
  for (let i = 0; i < 2; i++) {
    const before = tunnels;
    const seen = page.waitForResponse(response => response.url().startsWith("https://api.ipify.org/"));
    await ui.locator("#rotate").click();
    await seen;
    assert.ok(tunnels > before);
    await ui.waitForFunction(() => document.getElementById("result").textContent.includes("192.0.2.10"));
  }
  await ui.waitForFunction(() => document.getElementById("result").textContent.includes("আগের মতোই"));
  await ui.locator("#stop").click();
  console.log("PASS sticky provider repeats the same IP and the UI reports it");
} finally {
  await context?.close();
  relay?.stdin.end("\n");
  for (const server of servers) server.close();
}
