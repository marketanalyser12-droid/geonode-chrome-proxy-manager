const byId = id => document.getElementById(id);
async function send(type, data = {}) {
  const response = await chrome.runtime.sendMessage({type, ...data});
  if (!response?.ok) throw new Error(response?.error || "Extension unavailable.");
  return response.value;
}
async function render() {
  const state = await send("status");
  byId("settings").hidden = !!state.active;
  byId("running").hidden = !state.active;
  byId("route").textContent = state.active ? `ট্যাব ${state.tabId} · Proxy port ${state.port}` : "";
  byId("result").textContent = state.ip ? `ট্যাবে শেষ দেখা IP: ${state.ip}${state.same === true ? " (আগের মতোই)" : state.same === false ? " (বদলেছে)" : ""}` : "";
  byId("error").textContent = state.notice || "";
}
async function act(fn) {
  try { await fn(); await render(); }
  catch (error) { byId("error").textContent = error.message; }
}
byId("settings").onsubmit = event => {
  event.preventDefault();
  act(async () => {
    const [tab] = await chrome.tabs.query({active: true, currentWindow: true});
    const config = Object.fromEntries(["host","ports","scheme","username","password","mode"].map(id => [id, byId(id).value]));
    await send("start", {tabId: tab.id, config});
    byId("password").value = "";
  });
};
byId("verify").onclick = () => act(() => send("verify"));
byId("stop").onclick = () => act(() => send("stop"));
chrome.storage.onChanged.addListener((changes, area) => {
  if (area === "session" && changes.view) render().catch(() => {});
});
act(async () => {});
