"use strict";

const logQuery = document.querySelector("#logs-query");
const logSettings = document.querySelector("#logs-settings");
const logClear = document.querySelector("#logs-clear");
const logFeedback = document.querySelector("#logs-feedback");
const logCollect = document.querySelector("#logs-collect");
const logExport = document.querySelector("#logs-export");
let logViewVersion = 0;
let logPolicyWriter, logFilterTimer;
let logCollectionTimer, nextActivityLogPoll = 0, pendingLogReads = 0;
let followToday = true;

const coverageLabels = { received: "Received", unavailable: "Unavailable", off: "Request logging off",
  error: "Collection error", beyondRetention: "Beyond retention" };

function logList(selector, items, row) {
  document.querySelector(selector).replaceChildren(...items.map(row));
}

function usageName(row) {
  return row.key ? row.name + " · " + row.key.slice(0,8) : row.name;
}
function logUsage(row) {
  return element("li", [usageName(row), logCount(row.requests,"request"),
    `${row.promptTokens.toLocaleString()} tokens in · ${row.outputTokens.toLocaleString()} out`,
    row.missingCounts ? `${row.missingCounts} with incomplete counts` : "",
    `${row.bytesIn} B in · ${row.bytesOut} B out`].filter(Boolean).join(" · "));
}

const usageForm = document.querySelector("#key-usage");
usageForm.onsubmit = async event => {
  event.preventDefault();
  const note = document.querySelector("#usage-note"), table = document.querySelector("#usage-table");
  const button = usageForm.querySelector("button");
  button.disabled = table.hidden = true;
  note.textContent = "Reading retained requests…";
  try {
    const result = await api("logs/usage?" + new URLSearchParams(new FormData(usageForm)));
    note.textContent = [`${result.from} – ${result.through} · ${result.timeZone} · All clients`,
      result.partialDays ? `${result.partialDays} days with incomplete coverage` : "",
      result.byKey.length ? "Totals include only reported tokens." : "No retained requests."].filter(Boolean).join(" · ");
    table.querySelector("tbody").replaceChildren(...result.byKey.map(row => {
      const tr = element("tr");
      for (const value of [usageName(row), row.requests, row.promptTokens, row.outputTokens,
        row.promptTokens + row.outputTokens, row.missingCounts]) tr.append(element("td", value.toLocaleString()));
      return tr;
    }));
    table.hidden = !result.byKey.length;
  } catch (error) { note.textContent = error.message; }
  finally { button.disabled = false; }
};

function logCount(value, unit) { return `${value} ${unit}${value === 1 ? "" : "s"}`; }

function logDetail(entry) {
  const row = element("tr");
  const work = [entry.kind, entry.task ? operationNames[entry.task] : "", entry.alias, entry.keyName,
    entry.source?.address ? requestSource(entry.source) : ""].filter(Boolean);
  const route = entry.routes?.at(-1);
  const destination = [route?.name || entry.nodeName, entry.deployment, entry.outcome, entry.reason,
    entry.routes?.length > 1 ? `${entry.routes.length - 1} reroutes` : "",
    entry.input?.exact === false || entry.output?.exact === false ? "Incomplete payload" : ""].filter(Boolean);
  const durations = [
    [entry.elapsedMilliseconds, "elapsed"], [entry.queueMilliseconds, "queue"],
    [entry.loadMilliseconds, "load"], [entry.firstTokenMilliseconds, "first token"], [entry.firstOutputMilliseconds, "first output"]
  ].filter(([value]) => value != null).map(([value, label]) => `${label} ${Math.round(value)} ms`);
  if (entry.tokensPerSecond != null) durations.push(`${entry.tokensPerSecond.toFixed(1)} tokens/s`);
  if (entry.audioSeconds != null) durations.push(`${entry.audioSeconds.toFixed(2)} audio s`);
  row.append(element("td", timeLabel(entry.at)), element("td", work.join(" · ")),
    element("td", destination.join(" · ")), element("td", durations.join(" · ") || "Unavailable"));
  return row;
}

let logPolicySignature, diagnosticsSignature, latestLogs;
function renderLogPolicy(view) {
  const signature = JSON.stringify([view.settings, view.canManage, view.clear]);
  if (signature === logPolicySignature) return;
  logPolicySignature = signature;
  logPolicyWriter = recordWriter("logging", { value: view.settings, label: "Logging policy", page: "system/logging",
    requiresAdmin: () => !!networkView?.identity,
    read: async () => (await api("logs")).settings,
    write: async ({ baseline, changes }) => {
      const next = { ...baseline, ...changes };
      await api("logs/settings", { mode: next.mode, operational: next.operational, timeZone: next.timeZone,
        rawDays: next.rawDays, aggregateDays: next.aggregateDays, capMiB: next.capMiB, expectedRevision: baseline.revision });
      return (await api("logs")).settings;
    } });
  bindPreferences(logPolicyWriter, logSettings, document.querySelector("#logging-feedback"));
  logSettings.querySelector("fieldset").disabled = !view.canManage;
  logClear.querySelector("fieldset").disabled = !view.canManage;
  document.querySelector("#logs-policy-help").textContent = view.canManage
    ? "Retention and logging mode are applied by each enrolled node."
    : "Use Unlock in the top bar to change the network policy.";
  document.querySelector("#logs-clear-status").textContent = !view.clear.generation
    ? "Each node clears its own retained logs when it receives the deletion."
    : !view.clear.localApplied ? "Local deletion is pending."
      : view.clear.pending.length ? `Pending acknowledgement from ${view.clear.pending.map(peer => peer.name).join(", ")}.`
        : "All currently enrolled nodes acknowledged the clear.";
}
function renderLogDiagnostics(view) {
  if (!usageForm.elements.from.value) usageForm.elements.from.value = view.day;
  if (!usageForm.elements.through.value) usageForm.elements.through.value = view.day;
  const events = view.entries.filter(entry => entry.kind === "benchmark" || entry.kind === "operation").slice(0, 80);
  const { collectedAt, running, runningDay, error, sources } = view.collection;
  const signature = JSON.stringify([view.day, view.settings.timeZone, view.store, collectedAt, running, runningDay, error,
    sources.map(s => [s.name, s.coverage, s.shortened, s.dropped, s.fromCache]), view.byKey, view.bySource, events,
    view.requests, view.attempts, view.capped]);
  if (signature === diagnosticsSignature) return;
  diagnosticsSignature = signature;
  document.querySelector("#logs-storage").textContent = [
    `${(view.store.bytes / 1048576).toFixed(2)} MiB stored.`,
    view.store.shortened ? "The byte cap shortened retention." : "",
    view.store.droppedBytes || view.store.droppedRecords
      ? `${view.store.droppedRecords} records and ${view.store.droppedBytes} payload bytes dropped.` : "",
    view.store.error
  ].filter(Boolean).join(" ");
  document.querySelector("#logs-coverage-note").textContent = [
    `${view.day} · ${view.settings.timeZone}`,
    view.collection.running ? `Collecting ${view.collection.runningDay}…` :
      view.collection.collectedAt ? `Last collection ${timeLabel(view.collection.collectedAt)}` : "Local and previously received records",
    view.collection.error
  ].filter(Boolean).join(" · ");
  logList("#logs-coverage", view.collection.sources, source =>
    element("li", [source.name, coverageLabels[source.coverage], source.shortened ? "Shortened by byte cap" : "",
      source.dropped ? "Incomplete capture" : "", source.fromCache ? "Cached records available" : ""].filter(Boolean).join(" · ")));
  logList("#logs-keys", view.byKey, logUsage);
  logList("#logs-sources", view.bySource, logUsage);
  logList("#logs-entries", events, logDetail);
  document.querySelector("#logs-count").textContent =
    `${logCount(view.requests, "client request")} · ${logCount(view.attempts, "serving attempt")}.`;
}
function logRender(view) {
  renderLogPolicy(view);
  latestLogs = view;
  updateActivityHistory(view, logQuery.elements.key.value, logQuery.elements.source.value);
  if (!document.querySelector("#log-diagnostics").hidden) renderLogDiagnostics(view);
  if (logCollect.disabled !== view.collection.running) logCollect.disabled = view.collection.running;
  clearTimeout(logCollectionTimer);
  if (view.collection.running && !document.hidden)
    logCollectionTimer = setTimeout(() => pollLogCollection().catch(logError), 1500);
}

async function pollLogCollection() {
  if (document.hidden) return;
  const status = await api("logs/collection");
  if (status.running)
    logCollectionTimer = setTimeout(() => pollLogCollection().catch(logError), 1500);
  else
    await loadLogs();
}

document.querySelector('[data-reveal="log-diagnostics"]').addEventListener("click", () => {
  if (latestLogs) renderLogDiagnostics(latestLogs);
});

function logError(error) {
  logFeedback.classList.add("error");
  logFeedback.textContent = error.message;
}

async function loadLogs() {
  const version = ++logViewVersion;
  const values = new FormData(logQuery);
  if (followToday) values.delete("day");
  const query = new URLSearchParams([...values].filter(([, value]) => value));
  query.set("limit", activityLimit);
  pendingLogReads++;
  nextActivityLogPoll = performance.now() + 60000;
  try {
    const view = await api(`logs?${query}`);
    if (version !== logViewVersion) return;
    if (logQuery.elements.day.value !== view.day) fillInput(logQuery.elements.day, view.day);
    logRender(view);
  } catch (error) {
    if (version === logViewVersion) nextActivityLogPoll = 0;
    throw error;
  } finally { pendingLogReads--; }
}

logQuery.addEventListener("submit", event => {
  event.preventDefault();
  logFeedback.classList.remove("error");
  logFeedback.textContent = "";
  loadLogs().catch(logError);
});

logQuery.addEventListener("input", event => {
  if (event.isComposing) return;
  logViewVersion++;
  if (event.target.name === "day") followToday = !event.target.value;
  activityLimit = 80;
  document.querySelector("#request-history").scrollTop = 0;
  clearTimeout(logFilterTimer);
  logFilterTimer = setTimeout(() => loadLogs().catch(logError), 350);
});

logClear.addEventListener("submit", event => {
  event.preventDefault();
  perform(event.submitter, document.querySelector("#clear-feedback"), async () => {
    await api("logs/clear", { confirm: logClear.elements.confirm.checked }, "POST");
    logClear.reset();
    await loadLogs();
    return "Clear requested. Acknowledgements are shown above.";
  });
});

logCollect.addEventListener("click", async () => {
  logCollect.disabled = true;
  logFeedback.classList.remove("error");
  logFeedback.textContent = "";
  try {
    await api("logs/collect", { day: logQuery.elements.day.value }, "POST");
    await loadLogs();
  } catch (error) {
    logError(error);
    logCollect.disabled = false;
  }
});

logExport.addEventListener("click", async () => {
  logExport.disabled = true;
  logFeedback.classList.remove("error");
  logFeedback.textContent = "Preparing the available records and retained payloads…";
  try {
    const response = await fetch(`/api/local/logs/export?day=${encodeURIComponent(logQuery.elements.day.value)}`,
      { headers: { Authorization: `Bearer ${token}` }, cache: "no-store" });
    if (!response.ok) throw new Error("Mango could not export this day.");
    const url = URL.createObjectURL(await response.blob());
    const link = element("a");
    link.href = url;
    link.download = `mango-logs-${logQuery.elements.day.value}.zip`;
    link.click();
    setTimeout(() => URL.revokeObjectURL(url), 30000);
    logFeedback.textContent = "Download ready.";
  } catch (error) {
    logError(error);
  } finally {
    logExport.disabled = false;
  }
});

addEventListener("pagehide", () => clearTimeout(logCollectionTimer));
document.addEventListener("mango:administration", () => {
  const locked = !!networkView?.identity && !administration.token;
  logSettings.querySelector("fieldset").disabled = locked;
  logClear.querySelector("fieldset").disabled = locked;
});
