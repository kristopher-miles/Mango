"use strict";

const publicForm = document.querySelector("#public-form");
const publicState = document.querySelector("#public-state");
const publicCheck = document.querySelector("#public-check");
const publicFeedback = document.querySelector("#public-feedback");
const inferenceUrl = document.querySelector("#overview-url");
const copyInferenceUrl = document.querySelector("#overview-url-copy");
const inferenceUrlFeedback = document.querySelector("#overview-url-feedback");
let dashboard;
let dashboardRetry;

function renderInferenceAddress(network) {
  const joined = network.localNode && !network.reenroll;
  const addresses = network.tailnet.addresses;
  const origin = addresses.includes(network.localNode?.address) ? network.localNode.address : addresses[0];
  const url = joined && origin ? `${origin}/v1` : "";
  document.querySelector("#overview-inference").hidden = !joined;
  document.querySelector("#overview-url-offline").hidden = !!url;
  copyInferenceUrl.hidden = !url;
  if (inferenceUrl.textContent !== url) {
    inferenceUrl.textContent = url;
    inferenceUrlFeedback.textContent = "";
  }
}
copyInferenceUrl.addEventListener("click", async event => {
  if (event.detail > 1) return;
  const url = inferenceUrl.textContent;
  try {
    await navigator.clipboard.writeText(url);
    if (inferenceUrl.textContent === url) inferenceUrlFeedback.textContent = "URL copied.";
  } catch {
    if (inferenceUrl.textContent === url) inferenceUrlFeedback.textContent = "Could not copy the URL.";
  }
});
copyInferenceUrl.addEventListener("dblclick", () => navigate("network/keys"));

function requestSource(source) {
  if (!source?.address) return "Source unknown";
  const prefix = { proxyObserved: "Proxy observed", trustedProxy: "Client via trusted proxy", direct: "Direct client" }[source.provenance] || "Observed";
  return `${prefix} ${source.address}`;
}

const overviewWorkLimit = 5;
let overviewRequestSignature, overviewLogs, overviewHistoryReading, overviewHistoryError, nextOverviewHistory = 0;
let overviewPublic, overviewAttentionSignature;
const dismissedNotices = new Map();
const overviewReadErrors = new Map();

async function readOverviewSource(source, work, showError) {
  try {
    await work();
    overviewReadErrors.delete(source);
  } catch (error) {
    overviewReadErrors.set(source, error.message);
    showError(error);
  }
}

function renderOverviewRequests() {
  if (route.page !== "overview") return;
  const { running, waiting } = activitySnapshot;
  if (running != null) setText(document.querySelector("#overview-running"), String(running));
  if (waiting != null) setText(document.querySelector("#overview-waiting"), String(waiting));
  const entries = overviewLogs?.entries.filter(entry => entry.kind === "request" || entry.kind === "attempt") || [];
  const recent = activityRows(activitySnapshot, entries)
    .sort((a, b) => Number(b.live) - Number(a.live) ||
      Date.parse(b.finished || b.started) - Date.parse(a.finished || a.started))
    .slice(0, overviewWorkLimit).map(row => [row.model, [
      operationNames[row.operation], (activityStates[row.state] || ["unknown", "Unknown state"])[1],
      timeLabel(row.finished || row.started), row.reason
    ].filter(Boolean).join(" · ")]);
  const message = [activityFeedError, overviewHistoryError].filter(Boolean).join(" ") ||
    (recent.length ? "" : activityReceived === null || !overviewLogs ? "Loading recent work…" : "No recent work.");
  setText(document.querySelector("#overview-feed-status"), message);
  const signature = JSON.stringify(recent);
  if (overviewRequestSignature === signature) return;
  overviewRequestSignature = signature;
  document.querySelector("#overview-activity").replaceChildren(...recent.map(([name, description]) => {
    const row = element("li");
    row.append(element("strong", name), element("p", description, "muted"));
    return row;
  }));
}

async function loadOverviewHistory() {
  if (overviewHistoryReading || performance.now() < nextOverviewHistory) return;
  overviewHistoryReading = true;
  const query = `logs?limit=${overviewWorkLimit}`;
  try {
    const logs = await api(query);
    overviewLogs = logs;
    const requests = new Set(logs.entries.filter(entry => entry.kind === "request" || entry.kind === "attempt")
      .map(entry => entry.request || entry.id));
    if (requests.size < overviewWorkLimit) {
      const previous = new Date(Date.parse(logs.day) - 86400000).toISOString().slice(0, 10);
      const older = await api(`${query}&day=${previous}`);
      overviewLogs = { ...logs, entries: [...logs.entries, ...older.entries.filter(entry => entry.kind === "request" || entry.kind === "attempt")] };
    }
    overviewHistoryError = "";
  } catch (error) {
    overviewHistoryError = `Recent history is unavailable. ${error.message}`;
  } finally {
    nextOverviewHistory = performance.now() + 60000;
    overviewHistoryReading = false;
    renderOverviewRequests();
    renderOverviewAttention();
  }
}

function renderOverviewAttention() {
  if (route.page !== "overview") return;
  const notices = [];
  function add(id, title, message, page) {
    if (message) notices.push({ id, title, message, page });
  }

  const state = resourceView?.status, nodePort = view?.nodePort;
  add("protection", "Activity protection", state?.state === "fault" && (state.reason || "Protection requires attention."), "protection/activity");
  add("resource-read", "Local resources", resourceHistory.error, "protection/activity");
  add("resource-recovery", "Resource settings", resourceView?.recoveryWarning, "protection/memory");
  add("benchmark", "Benchmarks", resourceView?.forcedBenchmarkError, "serving/measurements");
  add("local-recovery", "Local settings", view?.recoveryWarning, "system/data");
  add("loopback-port", "Local port", nodePort?.unavailableLoopbackPort && `Port ${nodePort.unavailableLoopbackPort} is unavailable.`, "system/ports");
  add("tailnet-port", "Tailscale port", nodePort?.tailnetPortUnavailable && `Port ${nodePort.tailnetPort} is unavailable.`, "system/ports");
  add("network-recovery", "Network settings", networkView?.recoveryWarning, "network/recovery");
  add("network-listener", "Tailscale", overviewReadErrors.get("network") || networkView?.tailnet.error ||
    (networkView?.localNode && !networkView.tailnet.addresses.length && networkView.tailnet.message), "network/nodes");
  add("network-isolation", "Network isolated", networkView?.isolated && "This computer could not reconcile with its peers.", "network/nodes");
  add("public-ingress", "Public access", overviewReadErrors.get("public") || overviewPublic?.error ||
    (overviewPublic?.settings.enabled && overviewPublic.lastCheck?.reached === false && "The HTTPS endpoint could not be verified."), "network/public");
  add("provider-recovery", "Provider settings", overviewReadErrors.get("providers") || catalogView?.recoveryWarning, "serving");
  const owner = networkView?.localNode?.id || "local";
  for (const endpoint of catalogView?.endpoints || [])
    add(`provider-${endpoint.id}`, profileNames[endpoint.profile] || "Provider", endpoint.error ||
      (endpoint.credentialNeeded && "Provider credentials are required."),
      `serving/${owner}/${endpoint.id}`);
  for (const model of resourceView?.models || []) {
    if (!model.unsafe) continue;
    const deployment = catalogView?.models.find(item => item.id === model.id);
    const target = deployment ? `serving/${owner}/${deployment.endpointId}?${new URLSearchParams({ model: model.id, operation: model.operation })}` : "serving";
    add(`allocation-${model.id}-${model.operation}`, model.identifier,
      "The provider reported a memory allocation failure.", target);
  }
  add("log-store", "Log storage", overviewLogs?.store.error ||
    (overviewLogs?.store.shortened && "The storage limit shortened log retention."), "system/logging");
  add("log-drops", "Log storage", (overviewLogs?.store.droppedRecords || overviewLogs?.store.droppedBytes) &&
    `${overviewLogs.store.droppedRecords} records and ${overviewLogs.store.droppedBytes} payload bytes were dropped.`, "system/logging");
  add("log-collection", "Log collection", overviewLogs?.collection.error, "requests");
  add("feed", "Live requests", activityFeedError, "requests");
  add("history", "Recent work", overviewHistoryError, "requests");

  const seen = new Set();
  for (const entry of overviewLogs?.entries || []) {
    const failedOperation = entry.kind === "operation" && (entry.status >= 400 ||
      (["reconciliation", "transport"].includes(entry.outcome) && entry.reason?.startsWith("Mango could not")));
    const failedBenchmark = entry.kind === "benchmark" && entry.outcome === "failed";
    if (!failedOperation && !failedBenchmark) continue;
    const key = JSON.stringify([entry.node, entry.outcome, entry.deployment, entry.reason]);
    if (seen.has(key)) continue;
    seen.add(key);
    add(entry.id, failedBenchmark ? "Benchmark failed" : "Operational error",
      [entry.nodeName, entry.deployment, entry.reason, entry.status && `HTTP ${entry.status}`, timeLabel(entry.at)].filter(Boolean).join(" · "),
      failedBenchmark ? "serving/measurements" : "requests");
  }
  if (networkView && (!networkView.localNode || networkView.reenroll))
    add("network-setup", "Network setup", networkView.reenroll ? "Reconnect this computer to its network." : "Connect this computer to a network.", "network/setup");
  if (view?.settings.role === "contributor" && catalogView?.endpoints.length === 0)
    add("provider-setup", "Provider setup", "Connect a provider in Serving.", "serving");

  for (const [id, message] of dismissedNotices)
    if (!notices.some(notice => notice.id === id && notice.message === message)) dismissedNotices.delete(id);
  const visible = notices.filter(notice => dismissedNotices.get(notice.id) !== notice.message);
  const empty = overviewLogs || notices.length ? "No current notices." : "Checking for notices…";
  const signature = JSON.stringify([visible, empty]);
  if (signature === overviewAttentionSignature) return;
  overviewAttentionSignature = signature;

  const list = document.querySelector("#overview-attention");
  const focused = list.contains(document.activeElement) ? document.activeElement : null;
  const focusedId = focused?.closest("li")?.dataset.notice;
  list.replaceChildren(...(visible.length ? visible.map(({ id, title, message, page }) => {
    const row = element("li");
    row.dataset.notice = id;
    const link = element("a", title);
    link.href = `#/${page}`;
    const dismiss = action("Dismiss", () => {
      dismissedNotices.set(id, message);
      renderOverviewAttention();
    });
    dismiss.className = "quiet";
    dismiss.setAttribute("aria-label", `Dismiss ${title}`);
    const header = element("div", null, "notice-heading");
    header.append(link, dismiss);
    row.append(header, element("p", message));
    return row;
  }) : [element("li", empty, "muted")]));
  if (focusedId) {
    const row = [...list.children].find(item => item.dataset.notice === focusedId);
    (row?.querySelector(focused.tagName === "A" ? "a" : "button") ||
      list.querySelector("button") || document.querySelector("#overview-attention-title")).focus({ preventScroll: true });
  }
}
document.addEventListener("mango:route", () => { renderOverviewRequests(); renderOverviewAttention(); });

async function watchDashboard() {
  if (dashboard || document.visibilityState !== "visible" || !token) return;
  const controller = new AbortController();
  dashboard = controller;
  let reconnect = true;
  try {
    const response = await fetch("/api/local/network/events", {
      headers: { Authorization: `Bearer ${token}` }, signal: controller.signal, cache: "no-store"
    });
    if (!response.ok || !response.body) {
      reconnect = response.status !== 401 && response.status !== 429;
      throw new Error(response.status === 429 ? "Close another Mango dashboard to connect." : "The live feed is unavailable.");
    }
    if (activityFeedError) void renewBrowserSession();
    let pending = "";
    const reader = response.body.pipeThrough(new TextDecoderStream()).getReader();
    while (true) {
      const part = await reader.read();
      if (part.done) throw new Error("Live feed disconnected. Reconnecting…");
      pending += part.value;
      for (let end = pending.indexOf("\n"); end >= 0; end = pending.indexOf("\n")) {
        const frame = JSON.parse(pending.slice(0, end));
        pending = pending.slice(end + 1);
        if (frame.network) loadNetwork().catch(error => networkFeedback.textContent = error.message);
        if (frame.requests) {
          const reconnecting = !!activityFeedError;
          updateRequestActivity(frame.requests);
          renderOverviewRequests();
          if (reconnecting) renderOverviewAttention();
        }
      }
    }
  } catch (error) {
    if (!controller.signal.aborted) {
      activityFeedError = error.message;
      updateActivityTimers();
      requestActivityRender();
      renderOverviewRequests();
      renderOverviewAttention();
    }
  } finally {
    if (dashboard === controller) {
      dashboard = null;
      if (reconnect && !controller.signal.aborted && document.visibilityState === "visible")
        dashboardRetry = setTimeout(watchDashboard, 2000);
    }
  }
}

function stopDashboard() {
  clearTimeout(dashboardRetry);
  dashboard?.abort();
  dashboard = null;
}

addEventListener("pagehide", stopDashboard);
addEventListener("pageshow", watchDashboard);
document.addEventListener("visibilitychange", () => {
  if (document.visibilityState === "visible") {
    watchDashboard();
    if (token) loadNetwork().catch(error => networkFeedback.textContent = error.message);
  } else stopDashboard();
});

let publicWriter;
async function loadPublic() {
  const view = await api("public-ingress");
  publicWriter = recordWriter("public", { value: view.settings, label: "Public access", page: "network/public",
    read: async () => (await api("public-ingress")).settings,
    write: async ({ baseline, changes }) => {
      await api("public-ingress", { ...baseline, ...changes, expected: baseline });
      const accepted = await api("public-ingress");
      renderPublicState(accepted);
      return accepted.settings;
    } });
  bindPreferences(publicWriter, publicForm, publicFeedback);
  renderPublicState(view);
}
function renderPublicState(view) {
  overviewPublic = view;
  overviewReadErrors.delete("public");
  publicCheck.disabled = !view.listening || !view.settings.httpsOrigin;
  const state = view.listening ? `Local upstream listening at ${view.upstream}.` :
    view.settings.enabled ? "Public upstream is configured and could not listen." : "Public upstream is off.";
  const check = !view.lastCheck ? "HTTPS reachability has not been checked from this node." :
    `HTTPS ${view.lastCheck.reached ? "reached" : "not verified"} from this node at ${timeLabel(view.lastCheck.at)}.`;
  publicState.textContent = [state, view.error, view.settings.enabled ? check : ""].filter(Boolean).join(" ");
  renderOverviewAttention();
}

publicCheck.addEventListener("click", async () => {
  publicCheck.disabled = true;
  publicFeedback.classList.remove("error");
  publicFeedback.textContent = "Checking the HTTPS endpoint from this node…";
  try {
    const check = await api("public-ingress/check", {}, "POST");
    await loadPublic();
    publicFeedback.textContent = check.reached ? "The HTTPS endpoint reached this Mango upstream." :
      "The HTTPS endpoint could not be verified. Check the proxy and certificate.";
  } catch (error) {
    publicFeedback.classList.add("error");
    publicFeedback.textContent = error.message;
    publicCheck.disabled = false;
  }
});
