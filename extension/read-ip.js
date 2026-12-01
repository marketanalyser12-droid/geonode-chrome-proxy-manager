try {
  const raw = (document.querySelector("pre") || document.body).textContent.trim();
  const ip = JSON.parse(raw).ip;
  if (typeof ip === "string" && /^[0-9a-f:.]{2,45}$/i.test(ip)) {
    chrome.runtime.sendMessage({type: "observed", ip}).catch(() => {});
  }
} catch {
  // The service can return an error page instead of its JSON response.
}
