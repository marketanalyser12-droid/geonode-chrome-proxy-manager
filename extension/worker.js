let current;
let timer;
let ticking = false;
let queue = Promise.resolve();
const attempted = new Set();
const target = s => ({tabId: s.tabId});
const debug = (s, method, params = {}) => chrome.debugger.sendCommand(target(s), method, params);
const saveView = view => chrome.storage.session.set({view});

function parseConfig(input) {
  const host = input.host.trim().toLowerCase();
  if (!/^[a-z0-9.-]+$/.test(host) || host.length > 253 ||
      host.split(".").some(label => !/^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(label)))
    throw new Error("Dashboard-এর proxy hostname বা IPv4 দিন।");
  if (!["http", "https"].includes(input.scheme) || !["refresh", "60", "3"].includes(input.mode))
    throw new Error("Proxy protocol বা rotation mode ঠিক করুন।");
  if (!input.username.trim() || !input.password || /[:\r\n]/.test(input.username) || /[\r\n]/.test(input.password))
    throw new Error("Dashboard-এর proxy username ও password দিন।");
  if (/-(?:session|lifetime)-/i.test(input.username))
    throw new Error("এটি Sticky username। Dashboard-এ Rotating বেছে নতুন username কপি করুন।");
  const ports = new Set();
  for (const part of input.ports.split(",")) {
    const match = /^(\d{1,5})(?:-(\d{1,5}))?$/.exec(part.trim());
    if (!match) throw new Error("Port list বা range ঠিক করুন।");
    const first = Number(match[1]), last = Number(match[2] || match[1]);
    if (!first || last > 65535 || last < first || last - first > 31)
      throw new Error("Port range সঠিক হতে হবে, সর্বোচ্চ ৩২টি port।");
    for (let port = first; port <= last; port++) ports.add(port);
  }
  if (ports.size < 2 || ports.size > 32) throw new Error("২ থেকে ৩২টি আলাদা Rotating port দিন।");
  return {host, ports: [...ports], scheme: input.scheme, mode: input.mode,
    username: input.username.trim(), password: input.password};
}

async function publish(s) {
  if (s === current) await saveView({active: true, tabId: s.tabId, port: s.ports[s.index],
    notice: s.notice, ip: s.ip, same: s.same});
}

async function stop(notice = "") {
  const s = current;
  current = undefined;
  clearInterval(timer);
  attempted.clear();
  try {
    await chrome.proxy.settings.clear({scope: "regular"});
  } finally {
    if (s?.attached) await chrome.debugger.detach(target(s)).catch(() => {});
    await saveView({active: false, notice});
  }
}

// Proxy settings can outlive a worker or browser restart. Credentials live only in this worker.
const ready = (async () => {
  const {view} = await chrome.storage.session.get("view");
  if (view?.active) await chrome.debugger.detach({tabId: view.tabId}).catch(() => {});
  await stop(view?.active ? "সেশন বন্ধ হয়েছে। আবার Start চাপুন।" : "");
})();
function serial(fn) {
  const result = queue.then(() => ready).then(fn);
  queue = result.catch(() => {});
  return result;
}

async function rotate(s) {
  const index = (s.index + 1) % s.ports.length;
  const singleProxy = {scheme: s.scheme, host: s.host, port: s.ports[index]};
  await chrome.proxy.settings.set({scope: "regular", value: {mode: "fixed_servers", rules: {singleProxy}}});
  const actual = await chrome.proxy.settings.get({incognito: false});
  const applied = actual.value?.rules?.singleProxy;
  if (actual.levelOfControl !== "controlled_by_this_extension" || applied?.host !== s.host ||
      applied.port !== singleProxy.port || applied.scheme !== s.scheme)
    throw new Error("Chrome-এর proxy অন্য সেটিং বা extension নিয়ন্ত্রণ করছে।");
  s.index = index;
  s.notice = "";
  await publish(s);
}

async function start(tabId, input) {
  if (current) throw new Error("আগের সেশনটি Stop করুন।");
  const config = parseConfig(input);
  const tab = await chrome.tabs.get(tabId);
  if (tab.incognito || !/^https?:\/\//.test(tab.url || "")) throw new Error("সাধারণ Chrome-এ একটি HTTP/HTTPS ট্যাব খুলুন।");
  const control = await chrome.proxy.settings.get({incognito: false});
  if (!["controllable_by_this_extension", "controlled_by_this_extension"].includes(control.levelOfControl))
    throw new Error("Chrome এই extension-কে proxy বদলাতে দিচ্ছে না।");
  const s = {tabId, ...config, index: -1};
  current = s;
  try {
    await chrome.debugger.attach(target(s), "1.3");
    s.attached = true;
    await debug(s, "Network.enable");
    await debug(s, "Network.setCacheDisabled", {cacheDisabled: true});
    await debug(s, "Network.setBypassServiceWorker", {bypass: true});
    const {frameTree} = await debug(s, "Page.getFrameTree");
    s.frameId = frameTree.frame.id;
    await rotate(s);
    if (s.mode === "refresh") {
      await debug(s, "Fetch.enable", {patterns: [{urlPattern: "*", resourceType: "Document", requestStage: "Request"}]});
    } else {
      timer = setInterval(() => tick(s), Number(s.mode) * 1000);
    }
  } catch (e) {
    await stop();
    throw e;
  }
}

async function tick(s) {
  if (ticking || current !== s) return;
  ticking = true;
  try {
    await serial(async () => {
      if (current !== s) return;
      const tab = await chrome.tabs.get(s.tabId);
      if (tab.status === "loading" || !/^https?:\/\//.test(tab.url || "")) return;
      await rotate(s);
      // Navigate with GET so a timed refresh never resubmits a form body.
      await chrome.tabs.update(s.tabId, {url: tab.url});
    });
  } catch (e) {
    await serial(() => current === s && stop(e.message));
  } finally { ticking = false; }
}

chrome.debugger.onEvent.addListener((source, method, event) => {
  const s = current;
  if (!s || source.tabId !== s.tabId) return;
  if (method === "Network.loadingFailed" && event.type === "Document" && !event.canceled) {
    s.notice = String(event.errorText).slice(0, 100);
    publish(s).catch(() => {});
  }
  if (method !== "Fetch.requestPaused") return;
  const run = async () => {
    if (current !== s) return;
    try {
      if (event.frameId === s.frameId && event.request.method === "GET" && !event.redirectedRequestId &&
          /^https?:\/\//.test(event.request.url)) await rotate(s);
      await debug(s, "Fetch.continueRequest", {requestId: event.requestId});
    } catch (e) {
      await debug(s, "Fetch.failRequest", {requestId: event.requestId, errorReason: "Aborted"}).catch(() => {});
      s.notice = e.message;
      await publish(s);
    }
  };
  serial(run).catch(() => {});
});

chrome.debugger.onDetach.addListener(source => {
  const s = current;
  if (s && source.tabId === s.tabId)
    serial(() => current === s && stop("ট্যাব বা debugging সেশন বন্ধ হয়েছে।")).catch(() => {});
});

chrome.webRequest.onAuthRequired.addListener((request, respond) => {
  const s = current;
  if (!s || !request.isProxy || request.challenger.host.toLowerCase() !== s.host ||
      !s.ports.includes(request.challenger.port)) return respond({});
  if (attempted.has(request.requestId)) {
    s.notice = "Proxy authentication ব্যর্থ। Dashboard-এর Rotating credentials দেখুন।";
    publish(s).catch(() => {});
    return respond({cancel: true});
  }
  attempted.add(request.requestId);
  respond({authCredentials: {username: s.username, password: s.password}});
}, {urls: ["<all_urls>"]}, ["asyncBlocking"]);
const forget = r => attempted.delete(r.requestId);
chrome.webRequest.onCompleted.addListener(forget, {urls: ["<all_urls>"]});
chrome.webRequest.onErrorOccurred.addListener(forget, {urls: ["<all_urls>"]});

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
    switch (msg.type) {
      case "start": return start(msg.tabId, msg.config);
      case "stop": return stop();
      case "status": return (await chrome.storage.session.get("view")).view;
      case "verify":
        if (!current) throw new Error("আগে Start চাপুন।");
        chrome.tabs.update(current.tabId, {url: "https://api.ipify.org/?format=json"})
          .catch(e => { if (current) { current.notice = e.message; publish(current).catch(() => {}); } });
        return;
      default: throw new Error("Unknown action");
    }
  }).then(value => reply({ok: true, value}), e => reply({ok: false, error: e.message}));
  return true;
});
