let current;
let timer;
let queue = Promise.resolve();
const target = s => ({tabId: s.tabId});
const debug = (s, method, params = {}) => chrome.debugger.sendCommand(target(s), method, params);
const saveView = view => chrome.storage.session.set({view});
const validMode = mode => ["manual", "refresh", "3", "60"].includes(mode);

async function manager(operation, url) {
  const headers = {"X-Geonode-Control": "1"};
  if (url) headers["X-Geonode-Target"] = url.hostname + ":" + (url.port || (url.protocol === "https:" ? "443" : "80"));
  try {
    const response = await fetch("http://geonode-control.invalid/" + operation, {
      method: "POST", headers, cache: "no-store", redirect: "error", credentials: "omit",
      signal: AbortSignal.timeout(5000)
    });
    if (response.status === 204 && response.headers.get("X-Geonode-Manager") === "1") return;
  } catch { /* Outside the managed profile the reserved domain does not resolve. */ }
  throw new Error("Manager v0.1.2 থেকে Open Chrome চাপুন। সেই Chrome উইন্ডোতেই এক্সটেনশনটি ব্যবহার করুন।");
}

async function publish(s) {
  if (s === current) await saveView({active: true, mode: s.mode, nextAt: s.nextAt,
    notice: s.notice, ip: s.ip, same: s.same, tabId: s.tabId});
}

async function stop(notice = "") {
  const s = current;
  current = undefined;
  clearInterval(timer);
  if (s?.attached) await chrome.debugger.detach(target(s)).catch(() => {});
  await saveView({active: false, notice});
}

const ready = (async () => {
  const {view} = await chrome.storage.session.get("view");
  if (view?.active) await chrome.debugger.detach({tabId: view.tabId}).catch(() => {});
  await stop();
})();
function serial(fn) {
  const result = queue.then(() => ready).then(fn);
  queue = result.catch(() => {});
  return result;
}

async function navigate(s, url, requestFresh = false) {
  if (requestFresh) s.requested = true;
  // Return to the event loop so Fetch.requestPaused can run before the network request.
  chrome.tabs.update(s.tabId, {url}).catch(e => {
    if (current !== s) return;
    s.requested = false;
    s.notice = e.message;
    publish(s).catch(() => {});
  });
}

async function refreshTab(s, automatic) {
  const tab = await chrome.tabs.get(s.tabId);
  if (automatic && tab.status === "loading") return;
  if (!/^https?:\/\//.test(tab.url || "")) throw new Error("একটি HTTP/HTTPS পেজ খুলুন।");
  // Start a GET navigation instead of resubmitting any earlier form body.
  await navigate(s, tab.url, true);
}

async function setMode(s, mode) {
  if (!validMode(mode)) throw new Error("IP বদলানোর সময় বাছুন।");
  clearInterval(timer);
  s.mode = mode;
  s.nextAt = null;
  if (mode === "3" || mode === "60") {
    const ms = Number(mode) * 1000;
    s.nextAt = Date.now() + ms;
    const handle = setInterval(() => serial(async () => {
      if (current !== s || timer !== handle) return;
      s.nextAt = Date.now() + ms;
      await publish(s);
      await refreshTab(s, true);
    }).catch(e => { if (current === s) { s.notice = e.message; publish(s).catch(() => {}); } }), ms);
    timer = handle;
  }
  await publish(s);
}

async function start(tabId, mode) {
  if (current) throw new Error("আগের সেশনটি Stop করুন।");
  if (!validMode(mode)) throw new Error("IP বদলানোর সময় বাছুন।");
  const tab = await chrome.tabs.get(tabId);
  if (tab.incognito || !/^https?:\/\//.test(tab.url || "")) throw new Error("সাধারণ HTTP/HTTPS পেজ খুলুন।");
  await manager("session");
  const s = {tabId, mode};
  current = s;
  try {
    await chrome.debugger.attach(target(s), "1.3");
    s.attached = true;
    await debug(s, "Network.enable");
    await debug(s, "Network.setCacheDisabled", {cacheDisabled: true});
    await debug(s, "Network.setBypassServiceWorker", {bypass: true});
    const {frameTree} = await debug(s, "Page.getFrameTree");
    s.frameId = frameTree.frame.id;
    await debug(s, "Fetch.enable", {patterns: [{urlPattern: "*", resourceType: "Document", requestStage: "Request"}]});
    await setMode(s, mode);
  } catch (e) {
    await stop();
    throw e;
  }
}

chrome.debugger.onEvent.addListener((source, method, event) => {
  const s = current;
  if (!s || source.tabId !== s.tabId) return;
  if (method === "Network.loadingFailed" && event.type === "Document" && !event.canceled) {
    s.notice = String(event.errorText).slice(0, 100);
    publish(s).catch(() => {});
  }
  if (method !== "Fetch.requestPaused") return;
  serial(async () => {
    if (current !== s) return;
    try {
      if ((s.mode === "refresh" || s.requested) && event.frameId === s.frameId &&
          event.request.method === "GET" && !event.redirectedRequestId && /^https?:\/\//.test(event.request.url)) {
        s.requested = false;
        await manager("rotate", new URL(event.request.url));
        s.notice = "";
        await publish(s);
      }
      await debug(s, "Fetch.continueRequest", {requestId: event.requestId});
    } catch (error) {
      await debug(s, "Fetch.failRequest", {requestId: event.requestId, errorReason: "Aborted"}).catch(() => {});
      s.notice = error.message;
      await publish(s);
    }
  }).catch(() => {});
});

chrome.debugger.onDetach.addListener(source => {
  const s = current;
  if (s && source.tabId === s.tabId)
    serial(() => current === s && stop("ট্যাবের সেশন বন্ধ হয়েছে।")).catch(() => {});
});

chrome.runtime.onMessage.addListener((msg, sender, reply) => {
  if (sender.id !== chrome.runtime.id) return;
  if (msg.type === "observed") {
    const s = current;
    if (s && sender.tab?.id === s.tabId && sender.frameId === 0 &&
        new URL(sender.url).origin === "https://api.ipify.org" && /^[a-f0-9:.]{2,45}$/i.test(msg.ip)) {
      s.same = s.ip ? s.ip === msg.ip : null;
      s.ip = msg.ip;
      publish(s).catch(() => {});
    }
    reply({ok: true});
    return;
  }
  if (sender.url !== chrome.runtime.getURL("popup.html")) return;
  serial(async () => {
    if (msg.type === "start") return start(msg.tabId, msg.mode);
    if (msg.type === "stop") return stop();
    if (msg.type === "status") return (await chrome.storage.session.get("view")).view;
    if (!current) throw new Error("আগে Start চাপুন।");
    if (msg.type === "mode") return setMode(current, msg.mode);
    if (msg.type === "rotateNow") return refreshTab(current, false);
    if (msg.type === "verify") return navigate(current, "https://api.ipify.org/?format=json");
    throw new Error("Unknown action");
  }).then(value => reply({ok: true, value}), e => reply({ok: false, error: e.message}));
  return true;
});
