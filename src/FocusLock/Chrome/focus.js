async function refresh() {
  const sites = await chrome.runtime.sendMessage({type: "sites"});
  const list = document.querySelector("#sites");
  list.replaceChildren();
  for (const site of sites || []) {
    const row = document.createElement(site.subdomains ? "span" : "a");
    row.textContent = site.label;
    if (!site.subdomains) { row.href = site.startUrl; row.target = "_blank"; row.rel = "noopener"; }
    list.append(row);
  }
}
async function identify() {
  const proof = await chrome.runtime.sendNativeMessage("com.focuslock.chrome", {type: "identify"});
  if (proof?.handle) await chrome.runtime.sendMessage({type: "window", ...proof});
}
chrome.runtime.onMessage.addListener(msg => {
  if (msg.type === "identify") chrome.tabs.getCurrent().then(tab => {
    if (tab?.id === msg.tabId) { identify().catch(() => {}); refresh().catch(() => {}); }
  });
});
refresh().catch(() => {});
identify().catch(() => {});
