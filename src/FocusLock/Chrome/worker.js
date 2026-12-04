importScripts("rules.js");

const nativeHost = "com.focuslock.chrome";
const workspace = chrome.runtime.getURL("focus.html");
const idle = {type: "state", mode: "idle", revision: "", sites: []};
let state = idle;
let port;
let serial = Promise.resolve();
let scheduled = false;
let ready = false;
let lastReport;
const windows = new Map();
const displaced = new Map();

function run(work) {
  serial = serial.then(work).catch(error => {
    console.warn("FocusLock", String(error));
    if (state.mode === "focus") {
      ready = false;
      send({type: "ready", revision: state.revision, windows: []});
      send({type: "error", revision: state.revision});
    }
  });
}
function send(message) { try { port?.postMessage(message); } catch {} }
function connect() {
  if (port) return;
  const connection = chrome.runtime.connectNative(nativeHost);
  port = connection;
  connection.onMessage.addListener(message => {
    if (port !== connection) return;
    if (message.type === "state") run(() => apply(message));
    if (message.type === "open") run(() => openSite(message));
  });
  connection.onDisconnect.addListener(() => {
    void chrome.runtime.lastError;
    if (port !== connection) return;
    port = undefined;
    run(() => apply(idle));
    setTimeout(connect, 2500);
  });
  connection.postMessage({type: "hello", protocol: 1});
}
function navigationSurface(url) {
  return url === workspace || url === "chrome://newtab/" || url === "chrome://new-tab-page/" || url === "about:blank";
}
function permitted(tab) {
  const url = tab.pendingUrl || tab.url || "";
  return navigationSurface(url) || allowed(state.sites, url);
}
function ownTab(tab) { return tab.url === workspace || tab.pendingUrl === workspace; }
function gone(error) { return /No tab with id|No window with id|Invalid tab ID|closed|could not be found/i.test(String(error)); }
async function update(id, change) {
  try { return await chrome.tabs.update(id, change); } catch (e) { if (!gone(e)) throw e; }
}
async function volume(tab, mute) {
  if (mute && !tab.mutedInfo?.muted) await update(tab.id, {muted: true});
  if (!mute && tab.mutedInfo?.muted && tab.mutedInfo.extensionId === chrome.runtime.id) await update(tab.id, {muted: false});
}

async function apply(next) {
  state = next; ready = false; lastReport = undefined;
  const old = await chrome.declarativeNetRequest.getSessionRules();
  const supportsTopDomains = Object.values(chrome.declarativeNetRequest.RuleConditionKeys ?? {}).includes("topDomains");
  await chrome.declarativeNetRequest.updateSessionRules({removeRuleIds: old.map(r => r.id), addRules: documentRules(next.mode, next.sites, supportsTopDomains)});
  ready = true;
  await reconcile();
}
function schedule() {
  if (scheduled || state.mode === "idle" || !ready) return;
  scheduled = true;
  run(async () => { scheduled = false; if (ready) await reconcile(); });
}
function report() {
  if (!ready || state.mode !== "focus") return;
  const verified = [...windows.values()].filter(w => w.handle && w.proof).map(w => ({handle:w.handle, proof:w.proof}));
  const key = JSON.stringify(verified);
  if (key === lastReport) return;
  send({type:"ready", revision:state.revision, windows:verified});
  lastReport = key;
}

async function reconcile() {
  const all = await chrome.windows.getAll({populate:true, windowTypes:["normal","popup"]});
  const current = new Set(all.map(w => w.id));
  for (const id of windows.keys()) if (!current.has(id)) { windows.delete(id); displaced.delete(id); }
  for (const win of all) {
    if (win.incognito) continue;
    try { await reconcileWindow(win); } catch (e) { if (!gone(e)) throw e; }
  }
  report();
}
async function reconcileWindow(win) {
  const tabs = win.tabs || [];
  const selected = tabs.find(t => t.active);
  const anchor = tabs.find(ownTab);
  if (state.mode === "idle") {
    windows.delete(win.id);
    for (const tab of tabs) await volume(tab, false);
    const previous = displaced.get(win.id);
    if (selected && ownTab(selected) && tabs.some(t => t.id === previous)) await update(previous, {active:true});
    displaced.delete(win.id);
    // Only remove a tab created by this extension. Preserve a user window even if it is now empty.
    for (const tab of tabs.filter(ownTab)) {
      if (tabs.length === 1) await update(tab.id, {url:"chrome://newtab/"});
      else await chrome.tabs.remove(tab.id);
    }
    return;
  }
  for (const tab of tabs) {
    if (!ownTab(tab)) await volume(tab, state.mode === "lock" || !permitted(tab));
  }
  if (state.mode !== "focus" || win.type !== "normal") return;
  let entry = windows.get(win.id);
  if (!anchor || entry?.tabId !== anchor.id) {
    const tab = anchor || await chrome.tabs.create({windowId:win.id, url:workspace, active:false});
    entry = {tabId:tab.id}; windows.set(win.id, entry);
    if (anchor) chrome.runtime.sendMessage({type:"identify", tabId:tab.id}).catch(() => {});
  }
  if (selected && !permitted(selected)) {
    // Tab and SPA navigation may have changed while the audio and anchor updates were in flight.
    const [current] = await chrome.tabs.query({active:true, windowId:win.id});
    if (current && !permitted(current)) {
      displaced.set(win.id, current.id);
      await update(entry.tabId, {active:true});
    }
  }
}
async function openSite(message) {
  if (state.mode !== "focus" || state.revision !== message.revision) return;
  if (message.url !== null && !allowed(state.sites, message.url)) return;
  const existing = await chrome.windows.getLastFocused({windowTypes:["normal"]}).catch(() => null);
  const url = message.url || "chrome://newtab/";
  if (!existing) { await chrome.windows.create({url}); return; }
  const options = message.url ? (await chrome.tabs.query({windowType:"normal"})).filter(t => t.url === message.url && !t.incognito) : [];
  const match = options.find(t => t.windowId === existing.id) || options[0];
  if (match) await update(match.id, {active:true});
  else await chrome.tabs.create({windowId:existing.id, url, active:true});
  await chrome.windows.update(match?.windowId ?? existing.id, {focused:true});
}

chrome.runtime.onMessage.addListener((msg, sender, reply) => {
  if (sender.id !== chrome.runtime.id || sender.url !== workspace || !sender.tab) return;
  if (msg.type === "sites") { reply(state.sites); return; }
  if (msg.type !== "window" || !Number.isSafeInteger(msg.handle) || !Number.isSafeInteger(msg.proof)) return;
  run(async () => {
    const entry = windows.get(sender.tab.windowId);
    if (entry?.tabId === sender.tab.id) { Object.assign(entry, {handle:msg.handle, proof:msg.proof}); schedule(); }
  });
});
chrome.tabs.onActivated.addListener(async info => {
  connect();
  const entry = windows.get(info.windowId);
  const session = state;
  if (entry && ready && session.mode === "focus" && entry.tabId !== info.tabId) {
    const tab = await chrome.tabs.get(info.tabId).catch(() => null);
    if (tab?.active && state === session && !permitted(tab)) {
      displaced.set(info.windowId, tab.id);
      await update(entry.tabId, {active:true}).catch(() => {});
    }
  }
  schedule();
});
chrome.tabs.onUpdated.addListener((id, change) => {
  if (change.url !== undefined || change.status === "loading" || change.mutedInfo) schedule();
});
chrome.tabs.onRemoved.addListener(schedule);
chrome.tabs.onAttached.addListener(schedule);
chrome.windows.onCreated.addListener(schedule);
chrome.windows.onRemoved.addListener(schedule);
chrome.windows.onFocusChanged.addListener(id => { if (id !== chrome.windows.WINDOW_ID_NONE) send({type:"foreground"}); });
function pageLocationChanged({frameId}) { if (frameId === 0) schedule(); }
chrome.webNavigation.onHistoryStateUpdated.addListener(pageLocationChanged);
chrome.webNavigation.onReferenceFragmentUpdated.addListener(pageLocationChanged);
chrome.runtime.onStartup.addListener(connect);
chrome.runtime.onInstalled.addListener(connect);
chrome.action.onClicked.addListener(connect);
chrome.alarms.onAlarm.addListener(connect);
chrome.alarms.create("connect", {periodInMinutes:0.5});
connect();
