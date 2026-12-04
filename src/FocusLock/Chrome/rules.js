function hostName(value) {
  return value.toLowerCase().replace(/^\[|\]$/g, "").replace(/\.$/, "");
}

function allowed(sites, value) {
  let url;
  try { url = new URL(value); } catch { return false; }
  if (!["http:", "https:"].includes(url.protocol) || url.username || url.password) return false;
  const host = hostName(url.hostname);
  const port = Number(url.port || (url.protocol === "https:" ? 443 : 80));
  return sites.some(site => {
    if (site.scheme && site.scheme + ":" !== url.protocol) return false;
    if (site.port === -1 ? url.port !== "" : site.port !== port) return false;
    const expected = hostName(site.host);
    if (site.subdomains ? !host.endsWith("." + expected) : host !== expected) return false;
    return site.page === null || site.page === url.pathname + url.search + url.hash;
  });
}

function escapeRegex(value) {
  return Array.from(value, c => "\\.^$|?*+()[]{}".includes(c) ? "\\" + c : c).join("");
}

function documentRules(mode, sites, supportsTopDomains) {
  if (mode === "idle") return [];
  const resourceTypes = ["main_frame", "sub_frame"];
  const rules = [{id: 1, priority: 1, action: {type: "block"}, condition: {resourceTypes}}];
  if (mode !== "focus") return rules;
  for (const site of sites) {
    const name = hostName(site.host);
    const hostname = (site.subdomains ? "([^./:@?#]+\\.)+" : "") +
      escapeRegex(name.includes(":") ? "[" + name + "]" : name) + "\\.?";
    const origins = (site.scheme ? [site.scheme] : ["http", "https"]).map(scheme => {
      const defaultPort = scheme === "https" ? 443 : 80;
      return scheme + "://" + hostname + (site.port === -1 || site.port === defaultPort ? "" : ":" + site.port);
    });
    // Fragments are not sent over HTTP. Tab and same-document events check the full location.
    const path = site.page === null ? "/" : escapeRegex(site.page.split("#")[0]) + "$";
    rules.push({id: rules.length + 1, priority: 2, action: {type: "allow"},
      condition: {resourceTypes, regexFilter: "^(" + origins.join("|") + ")" + path, isUrlFilterCaseSensitive: true}});
  }
  // ChatGPT may renew its session or run a verification frame while a reply is in flight.
  if (sites.some(site => allowed([site], "https://chatgpt.com" + (site.page ?? "/")))) {
    const services = ["auth.openai.com", "sentinel.openai.com", "challenges.cloudflare.com",
      "tcr9i.chat.openai.com", "cdn.openaimerge.com"];
    const condition = {
      resourceTypes: ["sub_frame"],
      initiatorDomains: ["chatgpt.com", ...services]
    };
    // Also bind the entire frame chain to the top-level site on Chrome 145+.
    if (supportsTopDomains) condition.topDomains = ["chatgpt.com"];
    const endpoints = [...services.map(host => host + "/"), "chatgpt.com/backend-api/sentinel/", "chatgpt.com/cdn-cgi/challenge-platform/"];
    for (const endpoint of endpoints) {
      rules.push({id: rules.length + 1, priority: 2, action: {type: "allow"},
        condition: {...condition, urlFilter: "|https://" + endpoint}});
    }
  }
  return rules;
}
