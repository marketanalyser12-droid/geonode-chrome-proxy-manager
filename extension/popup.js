const byId = id => document.getElementById(id);
let view = {};
function showTiming() {
  const mode = byId("mode").value;
  let text;
  if (mode === "refresh") text = "পরের পেজ লোড বা রিফ্রেশে IP বদলানোর চেষ্টা হবে।";
  else if (mode === "manual") text = "“এখনই IP বদলান” চাপলে নির্বাচিত ট্যাবটি রিলোড হবে।";
  else if (view.active && view.nextAt && view.mode === mode) {
    const seconds = Math.max(0, Math.ceil((view.nextAt - Date.now()) / 1000));
    text = seconds ? `পরের চেষ্টা ${seconds.toLocaleString("bn")} সেকেন্ড পরে।` : "পরের রিলোডের অপেক্ষায়…";
  } else text = `Start চাপার ${mode === "3" ? "৩ সেকেন্ড" : "১ মিনিট"} পর প্রথম চেষ্টা হবে।`;
  byId("when").textContent = text;
}
setInterval(showTiming, 250);
async function send(type, data = {}) {
  const response = await chrome.runtime.sendMessage({type, ...data});
  if (!response?.ok) throw new Error(response?.error || "Extension unavailable.");
  return response.value;
}
async function render() {
  const state = await send("status");
  view = state;
  byId("start").hidden = !!state.active;
  byId("running").hidden = !state.active;
  if (state.active) byId("mode").value = state.mode;
  showTiming();
  byId("result").textContent = state.ip ? `ট্যাবে শেষ দেখা IP: ${state.ip}${state.same === true ? " (আগের মতোই)" : state.same === false ? " (বদলেছে)" : ""}` : "";
  byId("error").textContent = state.notice || "";
}
async function act(fn) {
  try { await fn(); await render(); }
  catch (error) { byId("error").textContent = error.message; }
}
byId("start").onclick = () => {
  act(async () => {
    const [tab] = await chrome.tabs.query({active: true, currentWindow: true});
    await send("start", {tabId: tab.id, mode: byId("mode").value});
  });
};
byId("verify").onclick = () => act(() => send("verify"));
byId("rotate").onclick = () => act(() => send("rotateNow"));
byId("mode").onchange = () => {
  if (view.active) act(() => send("mode", {mode: byId("mode").value}));
  else showTiming();
};
byId("stop").onclick = () => act(() => send("stop"));
chrome.storage.onChanged.addListener((changes, area) => {
  if (area === "session" && changes.view) render().catch(() => {});
});
act(async () => {});
