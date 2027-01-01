"use strict";

let catalogView, catalogLoading = false;
let servingNode = null, servingProvider = null, servingModel = null, addingProvider = false;
const capabilityFilters = new Set();
const inventoryRows = new Map();
let currentProviderWriter, selectionWriter;
const modelCards = new Map();
const providerFields = ["profile", "mode", "address", "executable", "modelFile", "strataControl", "strataModels"];
const modelFields = ["alias", ...servingFields];
const modelCategories = document.querySelector("#model-categories");
const lmLinkWarning = "For best resource management, run Mango separately on the device hosting LM Link models. Mango may behave in unexpected ways when remote resources are incorrectly served as local.";

function localOwner(owner) { return !owner || owner === "local" || owner === networkView?.localNode?.id; }
function intentLabel(desired, report) {
  if (!sameRevision(desired?.revision, report?.revision)) return "Pending host application";
  const text = { applied: "Applied", pending: "Waiting for host resources", localAction: "Local approval required", rejected: "Rejected by host" }[report.state] || "Unobserved";
  return report.reason ? `${text} · ${report.reason}` : text;
}
function selectOptions(select, choices, selected) {
  const key = JSON.stringify(choices);
  if (select.dataset.choices !== key) {
    select.replaceChildren(...choices.map(([value, text]) => { const option = element("option", text); option.value = value; return option; }));
    select.dataset.choices = key;
  }
  select.value = choices.some(([value]) => value === selected) ? selected : choices[0]?.[0] ?? "";
}
function selectedProvider() {
  if (localOwner(servingNode)) return localProviders().find(item => item.id === servingProvider);
  return networkView?.providerIntents.find(item => item.owner === servingNode && item.id === servingProvider);
}
function localProviders() {
  const endpoints = catalogView?.endpoints || [];
  return [...endpoints, ...(networkView?.providerIntents || []).filter(item => item.owner === networkView.localNode?.id && item.enabled && !endpoints.some(endpoint => endpoint.id === item.id))
    .map(item => ({ ...item, mode: "attached", pendingRegistration: true }))];
}
function providerRecord(endpoint, local) {
  return local ? { profile: endpoint.profile, mode: endpoint.mode, address: endpoint.address, executable: endpoint.executable || "", modelFile: endpoint.modelFile || "",
    strataControl: endpoint.strataControl || "", strataModels: endpoint.strataModels || "",
    token: "", clearToken: false, configurationRevision: endpoint.configurationRevision }
    : { profile: endpoint.profile, address: endpoint.address, enabled: endpoint.enabled, revision: endpoint.revision };
}
function wireProfile(profile) { return ["strata", "basalt"].includes(profile) ? "generic" : profile; }
function providerNeedsAdministration(owner, id, writer) {
  if (!networkView?.identity) return false;
  if (!localOwner(owner)) return true;
  if (!writer?.dirty.has("profile") && !writer?.dirty.has("address")) return false;
  const desired = networkView.providerIntents.find(item => item.owner === networkView.localNode?.id && item.id === id);
  return !(desired?.enabled && wireProfile(writer.value.profile) === desired.profile && writer.value.address === desired.address);
}
async function providerAction(button, message, work, success = "Updated.") {
  return perform(button, providerStatus, async () => { await work(); await loadProviders(true); await Promise.allSettled([loadNetwork(), loadResources()]); return success; }, message);
}
function showProviderAddress(fields) {
  fields.address.required = fields.profile.value === "generic";
  fields.address.placeholder = fields.profile.value === "generic" ? "Enter provider origin" : fields.profile.value === "strata" ? "http://127.0.0.1:18765" : fields.profile.value === "basalt" ? "http://127.0.0.1:18766" : fields.profile.value === "lmStudio" ? "http://127.0.0.1:1234" : fields.profile.value.startsWith("unsloth") ? "http://127.0.0.1:8888" : "http://127.0.0.1:8080";
}
function showProviderFields() {
  const local = localOwner(servingNode), fields = providerForm.elements;
  const strata = fields.profile.value === "strata";
  const basalt = fields.profile.value === "basalt";
  fields.profile.querySelector('option[value="strata"]').hidden = !local || view?.strataHostAvailable === false;
  fields.profile.querySelector('option[value="basalt"]').hidden = !local || view?.strataHostAvailable === false;
  for (const key of ["mode", "token", "clearToken"]) fields[key].closest("label").hidden = !local || strata || basalt;
  fields.clearToken.closest("label").hidden = !local || strata || basalt || addingProvider || !selectedProvider()?.credentialReference;
  fields.enabled.closest("label").hidden = local;
  document.querySelector("#provider-process").hidden = !local || !basalt && (fields.mode.value !== "managed" || !["llamaSingle", "llamaEmbedding"].includes(fields.profile.value));
  document.querySelector("#provider-executable-label").textContent = basalt ? "Authorized basalt.exe path" : "Authorized llama-server path";
  document.querySelector("#provider-model-file-label").textContent = basalt ? "Basalt configuration path" : "Local GGUF file path";
  document.querySelector("#provider-strata").hidden = !local || !strata;
  document.querySelector("#provider-help").textContent = strata
    ? "Mango manages a private Strata runtime and reserves this computer while it loads or serves. Loading may briefly slow Windows. Choose a prepared model below."
    : basalt ? "Mango starts this local Basalt runtime and stops its processes when releasing the model. Use a configuration with one named model."
    : !addingProvider && selectedProvider()?.pendingRegistration
      ? "Review the requested address and choose this computer's permissions before connecting. Credentials stay on this computer."
      : "Enter an address for a generic endpoint. Other profiles have local defaults. Mango saves provider tokens on this computer.";
  showProviderAddress(fields);
}
const enabledLabel = element("label", null, "checkbox"), enabledInput = element("input");
Object.assign(enabledInput, { name: "enabled", type: "checkbox", checked: true });
enabledLabel.append(enabledInput, "Enable provider request"); providerForm.querySelector(".inputs").append(enabledLabel);
const createProviderButton = element("button", "Connect provider"); createProviderButton.type = "submit";
providerForm.querySelector(".actions").prepend(createProviderButton);
providerForm.querySelector(".actions").append(document.querySelector("#provider-extra-actions"), document.querySelector("#provider-clear-token"));
document.querySelector("#provider-extra-actions").classList.remove("actions");
providerForm.addEventListener("change", showProviderFields);
for (const button of providerForm.querySelectorAll("[data-strata-folder]")) {
  button.addEventListener("click", () => perform(button, providerStatus, async () => {
    const record = providerForm.dataset.record;
    const { folder } = await api("providers/strata/folder", {}, "POST");
    if (!folder || record !== providerForm.dataset.record) return;
    const input = providerForm.elements[button.dataset.strataFolder];
    input.value = folder;
    input.dispatchEvent(new Event("change", { bubbles: true }));
    return "Strata folder selected.";
  }, "Choose a folder in Windows…"));
}
providerForm.addEventListener("submit", event => {
  event.preventDefault();
  if (!providerForm.dataset.record.startsWith("new:")) { currentProviderWriter?.flush(); return; }
  const fields = providerForm.elements, owner = servingNode, local = localOwner(owner);
  const endpoint = selectedProvider();
  const update = Object.fromEntries(providerFields.map(key => [key, fields[key].value]));
  const process = !document.querySelector("#provider-process").hidden;
  const strata = update.profile === "strata";
  const ownedRuntime = strata || update.profile === "basalt";
  providerAction(createProviderButton, "Connecting provider…", async () => {
    if (local) {
      const result = await api("providers", { ...update, id: endpoint?.pendingRegistration ? endpoint.id : null,
        mode: ownedRuntime ? "managed" : update.mode, token: ownedRuntime ? null : fields.token.value || null, clearToken: false,
        executable: process ? update.executable : null, modelFile: process ? update.modelFile : null,
        strataControl: strata ? update.strataControl : null, strataModels: strata ? update.strataModels : null });
      servingProvider = result.id;
    } else {
      const before = new Set(networkView.providerIntents.map(item => item.id));
      await api("network/providers", { owner, id: null, revision: null, profile: update.profile, address: update.address, enabled: true });
      const after = await api("network"); networkView = after;
      servingProvider = after.providerIntents.find(item => item.owner === owner && !before.has(item.id))?.id;
    }
    fields.token.value = ""; addingProvider = false;
  }, local ? "Provider connected. Choose a model below." : "Provider requested. The owning computer may need to approve its connection.");
});
function renderProvider() {
  const endpoint = selectedProvider(), local = localOwner(servingNode), fields = providerForm.elements;
  const desired = networkView?.providerIntents.find(item => item.owner === servingNode && item.id === servingProvider);
  const observed = networkView?.catalogs.find(item => item.node === servingNode)?.providers?.find(item => item.id === servingProvider);
  const newRegistration = addingProvider || !endpoint || endpoint.pendingRegistration;
  const approval = !addingProvider && endpoint?.pendingRegistration;
  const key = newRegistration ? `new:${servingNode}:${approval ? endpoint.id : ""}` : `provider:${local ? "local" : servingNode}:${endpoint.id}`;
  if (providerForm.dataset.record !== key) {
    providerForm.dataset.record = key;
    const fieldsPanel = document.querySelector("#provider-fields");
    fieldsPanel.hidden = !newRegistration;
    const toggle = document.querySelector("#provider-toggle");
    toggle.hidden = newRegistration;
    toggle.setAttribute("aria-expanded", String(!fieldsPanel.hidden));
    currentProviderWriter?.bindings.splice(0);
    currentProviderWriter = null;
    providerForm.reset();
    if (endpoint && !addingProvider) for (const name of [...providerFields, "enabled"]) fillInput(fields[name], endpoint[name]);
    fields.token.value = "";
    providerStatus.textContent = ""; delete providerStatus.dataset.feedback;
  }
  document.querySelector("#provider-heading").textContent = approval ? "Approve this connection" : newRegistration ? "Connect a provider" : profileNames[endpoint.profile];
  document.querySelector("#provider-form-title").textContent = newRegistration ? "New provider" : "Provider settings";
  const connection = document.querySelector("#provider-connection");
  connection.textContent = approval ? "Local approval required" : newRegistration ? "New connection" : local
    ? endpoint.loadingSince ? `Preparing Strata · ${Math.max(0, Math.floor((Date.now() - Date.parse(endpoint.loadingSince)) / 1000))}s`
      : endpoint.hostReserved ? "Computer reserved for Strata" : endpoint.online ? "Connected" : "Unreachable"
    : observed?.reachable ? "Reached at last observation" : "Unconfirmed";
  connection.className = `badge ${!newRegistration && (local ? endpoint.online : observed?.reachable) ? "good" : "warn"}`;
  connection.title = endpoint?.error || connection.textContent;
  document.querySelector("#provider-applied").textContent = newRegistration ? local ? "Credentials and process permissions stay on this computer." : "This requests a connection on the selected computer. Credentials and lifecycle permission are configured there."
    : local ? [endpoint.error, endpoint.exclusiveHost ? "Private loopback credential" : endpoint.credentialReference ? "Credential stored for this Windows user" : "No stored credential", desired ? `${intentLabel(desired, observed?.intent)} · Requested ${profileNames[desired.profile]} at ${desired.address}${desired.enabled ? "" : " · Disabled"}` : ""].filter(Boolean).join(" · ")
      : `${intentLabel(endpoint, observed?.intent)} · Applied address ${observed?.address || "unobserved"} · Observed ${timeLabel(observed?.observedAt)}`;
  createProviderButton.hidden = !newRegistration;
  document.querySelector("#model-serving-actions").hidden = !local || newRegistration ||
    !catalogView.models.some(model => model.endpointId === endpoint.id);
  createProviderButton.textContent = approval ? "Approve requested connection" : "Connect provider";
  fields.profile.disabled = fields.address.disabled = !!approval;
  document.querySelector("#provider-refresh").hidden = !local || newRegistration;
  document.querySelector("#provider-clear-token").hidden = !local || !endpoint?.credentialReference;
  if (!newRegistration) {
    const id = endpoint.id, owner = servingNode;
    currentProviderWriter = recordWriter(key, { value: providerRecord(endpoint, local), label: `${profileNames[endpoint.profile]} provider`, page: `serving/${owner}/${id}`,
      requiresAdmin: () => providerNeedsAdministration(owner, id, writers.get(key)),
      read: async () => {
        const source = local ? (await api("providers")).endpoints : (await api("network")).providerIntents;
        const item = source.find(item => item.id === id); if (!item) throw new Error("This provider was removed. Keep the draft or connect another provider.");
        return providerRecord(item, local);
      },
      write: async ({ baseline, changes }) => {
        const next = { ...baseline, ...changes };
        if (local) {
          const basalt = next.profile === "basalt";
          const process = basalt || next.mode === "managed" && ["llamaSingle", "llamaEmbedding"].includes(next.profile);
          const strata = next.profile === "strata";
          const ownedRuntime = strata || basalt;
          const accepted = await api("providers", { id, ...Object.fromEntries(providerFields.map(name => [name, next[name]])),
            mode: ownedRuntime ? "managed" : next.mode, token: ownedRuntime ? null : next.token || null, clearToken: !ownedRuntime && next.clearToken, expectedConfiguration: baseline.configurationRevision,
            executable: process ? next.executable || null : null, modelFile: process ? next.modelFile || null : null,
            strataControl: strata ? next.strataControl || null : null, strataModels: strata ? next.strataModels || null : null });
          if (providerForm.dataset.record === key) fields.token.value = "";
          return providerRecord(accepted, true);
        }
        await api("network/providers", { owner, id, revision: baseline.revision, profile: next.profile, address: next.address, enabled: next.enabled });
        return providerRecord((await api("network")).providerIntents.find(item => item.id === id), false);
      } });
    bindPreferences(currentProviderWriter, providerForm, providerStatus, { inputs: () => [...providerForm.querySelectorAll("input,select")].filter(input =>
      local ? input.name !== "enabled" && input.name !== "token" : ["profile", "address", "enabled"].includes(input.name)) });
    fields.token.onblur = async () => {
      if (!fields.token.value || !currentProviderWriter) return;
      const writer = currentProviderWriter, secret = fields.token.value;
      fields.token.value = "";
      writer.change("token", secret);
      const version = writer.versions.get("token");
      await writer.flush();
      if (writer.dirty.has("token") && ["pending", "updating"].includes(writer.state.kind)) await writer.flush();
      if (writer.versions.get("token") !== version) return;
      const failed = writer.dirty.has("token");
      writer.dirty.delete("token"); writer.invalid.delete("token"); writer.conflicts.delete("token");
      if (failed) writer.report("error", "Credential was not updated. Re-enter it after resolving the provider error.");
      else writer.changed(writer);
    };
    fields.token.onkeydown = event => { if (event.key === "Enter") { event.preventDefault(); fields.token.onblur(); } };
  } else {
    for (const input of providerForm.querySelectorAll("input,select")) {
      for (const [type, handler] of input.preferenceHandler || []) input.removeEventListener(type, handler);
      input.preferenceHandler = null; input.preferenceWriter = null;
    }
    fields.token.onblur = null; fields.token.onkeydown = null;
  }
  const actions = document.querySelector("#provider-extra-actions");
  const actionKey = `${key}:${endpoint?.canStop}:${!!administration.token}:${JSON.stringify(desired)}`;
  if (actions.dataset.key !== actionKey) {
    actions.dataset.key = actionKey; actions.replaceChildren();
    if (endpoint && !newRegistration && local) {
      if (desired?.enabled && (desired.address !== endpoint.address || desired.profile !== wireProfile(endpoint.profile))) actions.append(action("Approve requested connection", event => providerAction(event.currentTarget, "Approving connection…", async () => {
        const writer = currentProviderWriter;
        writer.change("profile", desired.profile); writer.change("address", desired.address);
        await writer.resume();
        if (writer.pending) throw new Error(writer.state.message);
      }, "Requested connection approved on this computer.")));
      if (endpoint.canStop) actions.append(action(endpoint.exclusiveHost ? "Stop and release computer" : "Stop owned process", event => providerAction(event.currentTarget, "Stopping provider…", () => api(`providers/${endpoint.id}/stop`, {}), "Process stopped.")));
      const remove = action(desired?.enabled === false ? "Confirm disable on this computer" : "Remove provider", event => {
        if (confirm("Remove this provider registration? Model files remain on disk.")) providerAction(event.currentTarget, "Removing provider…", async () => {
          await api(`providers/${endpoint.id}`, null, "DELETE"); servingProvider = null;
        }, "Provider removed.");
      }); actions.append(remove);
    }
  }
  showProviderFields();
}
function modelRecord(desired, local) {
  if (desired) return { alias: desired.alias ?? "", ratings: desired.ratings, ...Object.fromEntries(servingFields.map(key => [key, desired.serving?.[key] ?? null])), revision: desired.revision };
  return { alias: local.alias ?? "", ratings: local.options.ratings, ...Object.fromEntries(servingFields.map(key => [key, local.options[key] ?? null])), revision: local.options.revision };
}
function isLmLinkModel(item) { return (item.local?.model.origin ?? item.observed?.origin) === "lmLink"; }
function servingModels() {
  if (!catalogView) return [];
  const models = nodeInventory(catalogView, networkView, servingNode, localOwner(servingNode), profileNames);
  return models.sort((left, right) => Number(isLmLinkModel(left)) - Number(isLmLinkModel(right)));
}
function modelPage(item) {
  const endpoint = item.local?.endpointId ?? item.observed?.endpoint;
  return `serving/${item.owner}${endpoint ? "/" + endpoint : ""}?model=${encodeURIComponent(item.id)}`;
}
function modelWriter(item) {
  const local = localOwner(item.owner), key = `model:${local ? "local" : item.owner}:${item.id}`;
  const shared = !!item.desired;
  const read = async () => {
    // Reuse the readback for suggestions on the next deployment, even before the next poll.
    if (shared) {
      const desired = (await loadNetwork()).models.find(model => model.owner === item.owner && model.deployment === item.id);
      if (!desired) throw new Error("The requested model is no longer present."); return modelRecord(desired);
    }
    await loadProviders(true);
    const model = catalogView.models.find(model => model.id === item.id);
    if (!model) throw new Error("The model is no longer in the inventory."); return modelRecord(null, model);
  };
  return recordWriter(key, { value: modelRecord(item.desired, item.local), label: item.desired?.alias || item.local?.alias ||
    providerIdentifiers(item)[0] || item.observed?.displayName || "Model",
    page: modelPage(item), requiresAdmin: () => !!networkView?.identity,
    read, write: async ({ baseline, changes }) => {
      const next = { ...baseline, ...changes };
      if (shared) await api("network/models", { owner: item.owner, deployment: item.id, revision: baseline.revision,
        alias: next.alias, ratings: next.ratings, expectedRatings: baseline.ratings,
        serving: Object.fromEntries(servingFields.map(name => [name, next[name]])) });
      else await api("providers/models", { id: item.id, ...next });
      return read();
    } });
}
function ratingEditor(writer) {
  const fieldset = element("fieldset"), rows = element("div");
  fieldset.append(element("legend", "Exact model ratings"), rows);
  const changed = () => {
    const entries = [...rows.children].map(row => [...row.querySelectorAll("input")]);
    const valid = entries.every(([label, rating]) => label.validity.valid && rating.validity.valid) && new Set(entries.map(([label]) => label.value.trim())).size === entries.length;
    for (const [label, rating] of entries) { label.setAttribute("aria-invalid", String(!valid)); rating.setAttribute("aria-invalid", String(!rating.validity.valid)); }
    writer.change("ratings", Object.fromEntries(entries.map(([label, rating]) => [label.value.trim(), rating.value === "" ? null : rating.valueAsNumber])), { valid });
  };
  function row(label, value) {
    const node = element("div", null, "rating-row");
    const name = labeledInput("Capability", "capability", "text", label), rating = labeledInput("Rating · 0–5", "rating", "number", value);
    Object.assign(name.lastElementChild, { maxLength: 100, required: true }); Object.assign(rating.lastElementChild, { min: 0, max: 5 });
    const remove = action("", () => { node.remove(); changed(); writer.flush(); });
    remove.title = "Remove rating"; remove.setAttribute("aria-label", remove.title); remove.append(glyph("close"));
    node.append(name, rating, remove);
    node.addEventListener("input", event => { if (!event.isComposing) changed(); }); node.addEventListener("compositionend", changed);
    node.addEventListener("focusout", () => writer.flush()); return node;
  }
  fieldset.refreshRatings = () => {
    const signature = JSON.stringify(writer.value.ratings || {});
    if (fieldset.dataset.ratings === signature || rows.contains(document.activeElement) || writer.invalid.has("ratings")) return;
    rows.replaceChildren(...Object.entries(writer.value.ratings || {}).map(([label, value]) => row(label, value)));
    fieldset.dataset.ratings = signature;
  };
  fieldset.refreshRatings();
  fieldset.append(action("Add rating", () => { const entry = row("", null); rows.append(entry); entry.querySelector("input").focus(); changed(); }));
  return fieldset;
}
function readinessText(item) {
  const readiness = modelReadiness(item);
  if (readiness) return `${item.local ? "" : "At last observation: "}${readiness.reason || readiness.label}${item.local ? "" : ` · ${timeLabel(networkView?.catalogs.find(x => x.node === item.owner)?.observedAt)}`}`;
  if (!item.local) return item.observed ? `Last observed ${timeLabel(networkView?.catalogs.find(x => x.node === item.owner)?.observedAt)} · ${item.observed.locallyAvailable ? "Available then" : "Unavailable then"}` : "Awaiting host observation";
  return "Checking serving readiness…";
}
function modelReadiness(item) {
  if (!item.local) return item.observed?.readiness;
  const targets = (resourceView?.models || []).filter(model => model.id === item.id);
  return (targets.find(model => resourceKey(model) === resourceTarget.value) || targets.find(model => model.readiness?.available) || targets[0])?.readiness;
}
function aliasField(label, input) {
  const field = element("div", null, "alias-field"), list = element("div", null, "alias-options");
  field.append(label, list);
  list.id = "alias-suggestions";
  list.setAttribute("role", "listbox");
  list.setAttribute("aria-label", "Aliases with matching inputs and outputs");
  input.placeholder = "Optional";
  input.autocomplete = "off";
  input.setAttribute("role", "combobox");
  input.setAttribute("aria-autocomplete", "list");
  input.setAttribute("aria-controls", list.id);
  let aliases = [], active = -1;
  function close() {
    list.hidden = true;
    input.setAttribute("aria-expanded", "false");
    input.removeAttribute("aria-activedescendant");
    active = -1;
  }
  function show(query = "") {
    close();
    const filter = query.toLowerCase();
    const choices = aliases.filter(alias => alias.toLowerCase().includes(filter));
    if (!choices.length) return;
    list.replaceChildren(...choices.map((alias, i) => {
      const option = element("div", alias);
      option.setAttribute("role", "option");
      option.id = list.id + "-" + i;
      return option;
    }));
    const box = input.getBoundingClientRect();
    list.classList.toggle("above", innerHeight - box.bottom < 205 && box.top > innerHeight - box.bottom);
    list.hidden = false;
    list.scrollTop = 0;
    input.setAttribute("aria-expanded", "true");
  }
  function open() {
    aliases = matchingAliases(input.modelFacts, catalogView, networkView);
    show();
  }
  function choose(option) {
    input.value = option.textContent;
    input.dispatchEvent(new Event("input", { bubbles: true }));
    close();
  }
  input.addEventListener("focus", open);
  input.addEventListener("click", () => { if (list.hidden) open(); });
  input.addEventListener("input", () => show(input.value));
  input.addEventListener("blur", () => { close(); aliases = []; list.replaceChildren(); });
  list.addEventListener("mousedown", event => event.preventDefault());
  list.addEventListener("click", event => {
    const option = event.target.closest('[role="option"]');
    if (option) choose(option);
  });
  input.addEventListener("keydown", event => {
    if (event.isComposing) return;
    if (event.key === "Escape") { close(); return; }
    if (event.key === "Enter" && active >= 0) {
      event.preventDefault();
      choose(list.children[active]);
      return;
    }
    if (!["ArrowDown", "ArrowUp"].includes(event.key)) return;
    if (list.hidden) open();
    if (list.hidden) return;
    event.preventDefault();
    if (active >= 0) list.children[active].setAttribute("aria-selected", "false");
    const count = list.childElementCount;
    active = event.key === "ArrowDown" ? (active + 1) % count : active <= 0 ? count - 1 : active - 1;
    const option = list.children[active];
    option.setAttribute("aria-selected", "true");
    input.setAttribute("aria-activedescendant", option.id);
    option.scrollIntoView({ block: "nearest" });
  });
  close();
  return field;
}

function renderModelCard(item) {
  const key = `${item.owner}:${item.id}`, local = !!item.local, facts = item.local?.model || item.observed;
  const writer = modelWriter(item);
  let card = modelCards.get(key);
  if (!card) {
    card = element("article", null, "model-card"); card.dataset.model = item.id;
    const heading = element("div", null, "model-heading"), title = element("h3"), badge = element("span", null, "badge");
    const meta = element("div", null, "model-heading-meta"), link = element("span", null, "model-link-mark");
    link.append(glyph("lm-link")); link.tabIndex = 0; link.title = lmLinkWarning;
    link.setAttribute("role", "img"); link.setAttribute("aria-label", `LM Link. ${lmLinkWarning}`);
    meta.append(link, badge); heading.append(title, meta);
    card.append(heading, element("p", "", "model-facts muted"), element("p", "", "model-readiness"), element("div", "", "readiness-action"), element("p", "", "model-applied muted"));
    const form = element("form"), inputs = element("div", null, "inputs");
    for (const [label, name, type] of [["Alias", "alias", "text"], ["Fallback context · tokens", "servedContext", "number"],
      ["Embedding dimensions", "embeddingDimensions", "number"], ["Embedding family", "embeddingFamily", "text"], ["Media tokens per item", "mediaTokensPerItem", "number"]]) {
      const field = labeledInput(label, name, type, writer.value[name]), input = field.lastElementChild;
      if (type === "number") { input.min = "1"; input.max = name === "embeddingDimensions" ? "65536" : "4194304"; }
      else input.maxLength = 200;
      if (name.startsWith("embedding")) field.hidden = !facts?.operations.includes("embeddings");
      if (name === "mediaTokensPerItem") field.hidden = !facts?.inputs.some(value => ["image", "audio"].includes(value));
      inputs.append(name === "alias" ? aliasField(field, input) : field);
    }
    form.append(inputs); card.append(form, ratingEditor(writer));
    const feedback = element("p", null, "field-status"); feedback.setAttribute("role", "status"); card.append(feedback);
    bindPreferences(writer, form, feedback);
    card.append(element("div", null, "actions")); modelCards.set(key, card);
  }
  card.classList.toggle("selected", servingModel === item.id);
  markProvider(card, item);
  card.querySelector("[name=alias]").modelFacts = facts;
  card.querySelector("fieldset").refreshRatings();
  for (const input of card.querySelectorAll("[name^=embedding]")) input.closest("label").hidden = !facts?.operations?.includes("embeddings") && !writer.dirty.has(input.name);
  card.querySelector("[name=mediaTokensPerItem]").closest("label").hidden = !facts?.inputs?.some(value => ["image", "audio"].includes(value)) && !writer.dirty.has("mediaTokensPerItem");
  const identifiers = providerIdentifiers(item);
  card.querySelector("h3").textContent = item.providerLabel;
  card.querySelector(".model-link-mark").hidden = !isLmLinkModel(item);
  card.querySelector(".badge").textContent = local ? item.local.instance ? item.local.busy || item.local.instance.busy ? "Busy" : "Loaded" : "Unloaded" : "Remote";
  const origin = facts?.origin === "local" ? "Local to LM Studio" : facts?.origin === "lmLink" ? `LM Link${facts.sourceDevice ? ` · ${facts.sourceDevice}` : ""}` : "";
  const timing = local
    ? resourceView?.models.find(model => model.id === item.id && model.operation === "chat")
    : item.observed?.workloads?.find(work => work.limit.operation === "chat");
  const rate = timing?.generationTokensPerSecond;
  card.querySelector(".model-facts").textContent = [identifiers.length ? `Provider ${identifiers.length === 1 ? "ID" : "IDs"} ${identifiers.join(", ")}` : "",
    origin, (facts?.operations || []).map(key => operationNames[key]).join(", "),
    rate == null ? "" : `${rate.toFixed(1)} tokens/s (${timing.providerGenerationRate === true
      ? "provider reported" : timing.providerGenerationRate === false ? "stream estimate" : "source unrecorded"})`,
    facts?.inputs?.length ? `${facts.inputs.join(", ")} → ${(facts.outputs || []).join(", ")}` : "Capabilities unobserved",
    (facts?.tools || facts?.clientTools) ? "Function tools" : "", facts?.structuredOutput ? "Structured output" : "", `Context ${item.local?.context ?? item.observed?.context ?? "unconfirmed"}`].filter(Boolean).join(" · ");
  card.querySelector(".model-readiness").textContent = readinessText(item);
  const next = modelReadiness(item)?.action, nextAction = card.querySelector(".readiness-action");
  if (nextAction.dataset.action !== (next || "")) {
    nextAction.dataset.action = next || ""; nextAction.replaceChildren();
    if (local && next) {
      const labels = { qualification: "Set local limits", contribution: "Contribution control", provider: "Provider settings", model: "Model limits", protection: "Review protection", observations: "Refresh observations" };
      if (labels[next]) nextAction.append(action(labels[next], () => {
        if (next === "protection") navigate("protection/activity");
        else if (next === "observations") loadResources().catch(error => resourceFeedback.textContent = error.message);
        else if (next === "qualification") resourceTarget.focus();
        else if (next === "contribution") {
          if (document.querySelector("#provider-fields").hidden) document.querySelector("#provider-toggle").click();
          document.querySelector(".serving-quick [data-setting=role]").focus();
        }
        else if (next === "provider") {
          servingProvider = item.endpointId;
          addingProvider = false;
          renderServing();
          if (document.querySelector("#provider-fields").hidden) document.querySelector("#provider-toggle").click();
          providerForm.elements.address.focus();
        }
        else card.querySelector("[name=servedContext]").focus();
      }));
    }
  }
  const appliedAlias = item.local ? item.local.alias : item.observed?.effectiveAlias;
  card.querySelector(".model-applied").textContent = item.desired ?
    [intentLabel(item.desired, item.observed?.intent), appliedAlias && `Applied alias ${appliedAlias}`].filter(Boolean).join(" · ") : "Settings on this computer";
  const actions = card.querySelector(".actions"), endpoint = catalogView.endpoints.find(entry => entry.id === item.local?.endpointId);
  const disabled = item.local?.servingDisabled === true;
  const actionKey = `${local}:${item.local?.instance?.id}:${item.local?.eligible}:${disabled}:${item.local?.options?.revision}:${item.local?.yolo}:${catalogView.selected}:${servingModel}:${endpoint?.canLoad}:${endpoint?.canUnload}:${endpoint?.exclusiveHost}`;
  if (actions.dataset.key !== actionKey) {
    actions.dataset.key = actionKey; actions.replaceChildren();
    if (local && endpoint) {
      const yolo = item.local.yolo === true;
      const capacity = action("Provider-managed capacity (YOLO)", event => providerAction(event.currentTarget,
        "Updating provider capacity policy…",
        () => api(`providers/models/${item.id}/yolo`, { enabled: !yolo, revision: item.local.options.revision }),
        yolo ? "Checked co-residency enabled." : "YOLO enabled: native provider owns capacity."));
      capacity.setAttribute("aria-pressed", String(yolo));
      capacity.title = "YOLO uses native provider capacity checks alongside other YOLO models. Mango swaps idle models when demand changes resource mode.";
      if (!endpoint.exclusiveHost) actions.append(capacity);
      const serve = action("Serving enabled", event => providerAction(event.currentTarget,
        disabled ? "Enabling serving…" : "Disabling serving…",
        () => api(`providers/models/${item.id}/serving`, { enabled: disabled }),
        disabled ? "Serving enabled." : "Serving disabled."));
      serve.setAttribute("aria-pressed", String(!disabled)); actions.append(serve);
      const select = action(item.id === catalogView.selected ? "Preferred model" : "Use locally", event => providerAction(event.currentTarget, "Selecting model…", async () => {
        await selectionWriter.change("id", item.id, { immediate: true });
        if (selectionWriter.pending) throw new Error(selectionWriter.state.message);
      }, "Preferred model updated."));
      select.setAttribute("aria-pressed", String(item.id === catalogView.selected));
      select.disabled = !item.local.eligible || item.id === catalogView.selected; actions.append(select);
      if (!item.local.eligible) select.title = "A preferred local deployment must be loaded and eligible. Automatic placement can load qualified models on demand.";
      const load = !item.local.instance;
      if (facts.installed && (load ? endpoint.canLoad && facts.supportsLoad : endpoint.canUnload && facts.supportsUnload))
        actions.append(action(load ? "Load" : "Unload", event => providerAction(event.currentTarget, load ? "Loading model…" : "Unloading model…", () => api("providers/lifecycle", { id: item.id, load }), load ? "Load observed." : "Unload observed.")));
    } else { const hint = element("span", "Lifecycle and limits are managed on the owning computer.", "muted"); actions.append(hint); }
  }
  return card;
}
function markProvider(element, item) {
  element.dataset.provider = item.endpointId || "";
  if (item.providerHue == null) element.style.removeProperty("--provider-hue");
  else element.style.setProperty("--provider-hue", item.providerHue);
}
function inventoryRow(item, keys, state, duplicateName) {
  let button = inventoryRows.get(item.id);
  if (!button) {
    button = action("", () => {
      servingModel = item.id;
      const expanded = document.querySelector(".serving-grid").classList.contains("expanded");
      if (expanded) toggleInventory();
      const endpoint = button.dataset.provider;
      if (!addingProvider && endpoint && endpoint !== servingProvider) {
        servingProvider = endpoint;
        renderServing();
      } else { renderServingModels(); renderQualification(); }
      button.focus({ preventScroll: true });
    });
    button.className = "inventory-row"; button.dataset.model = item.id; inventoryRows.set(item.id, button);
  }
  const name = inventoryName(item), lmLink = isLmLinkModel(item);
  const identity = [name, item.desired?.alias || item.local?.alias, ...providerIdentifiers(item), item.id].filter(Boolean);
  const signature = JSON.stringify([identity, keys, state, !!item.local, lmLink, duplicateName, item.providerLabel, item.endpointId, item.providerHue]);
  if (button.dataset.signature !== signature) {
    button.dataset.signature = signature;
    markProvider(button, item);
    const marks = element("span", null, "row-marks");
    for (const key of keys) marks.append(glyph(...capabilities[key]));
    const status = residencyNames[state] + (item.local ? "" : " at last host observation");
    const icon = glyph(state, status); icon.classList.add("res-" + state);
    if (lmLink) marks.append(glyph("lm-link", lmLinkWarning));
    const title = element("span", name, "inventory-name");
    title.append(element("small", item.providerLabel, "muted"));
    if (duplicateName) title.append(element("small", item.id, "muted"));
    button.replaceChildren(icon, title, marks);
    button.title = [...new Set(identity), item.providerLabel, status, ...keys.map(key => capabilities[key][1]), lmLink ? "LM Link" : ""].filter(Boolean).join(" · ");
    button.setAttribute("aria-label", button.title);
  }
  const active = item.id === servingModel;
  button.setAttribute("aria-pressed", String(active)); button.tabIndex = active ? 0 : -1;
  return button;
}
function toggleInventory() {
  const expanded = document.querySelector(".serving-grid").classList.toggle("expanded");
  const button = document.querySelector("#inventory-expand");
  button.setAttribute("aria-pressed", String(expanded));
  button.title = expanded ? "Show model inspector" : "Expand inventory";
  button.setAttribute("aria-label", button.title);
  button.querySelector("use").setAttribute("href", "/glyphs.svg#" + (expanded ? "collapse" : "expand"));
}
const historyDialog = document.querySelector("#model-history");
const historyControl = document.querySelector("#inventory-history");
function renderModelHistory() {
  const saved = (networkView?.historicalModels || []).filter(model => model.owner === servingNode);
  historyControl.hidden = !saved.length;
  if (!historyDialog.open) return;
  const host = document.querySelector("#serving-node").selectedOptions[0]?.textContent;
  document.querySelector("#history-title").textContent = "Model history · " + host;
  const list = document.querySelector("#history-models");
  const signature = JSON.stringify(saved);
  if (list.dataset.signature === signature) return;
  list.dataset.signature = signature;
  list.replaceChildren(...saved.sort((a, b) => a.name.localeCompare(b.name)).map(model => {
    const row = element("article");
    row.append(element("strong", model.name));
    function scores(ratings) {
      return Object.entries(ratings || {}).filter(([, score]) => score != null)
        .map(([label, score]) => label + " " + score + "/5").join(" · ");
    }
    const exact = scores(model.ratings), alias = scores(model.aliasRatings);
    if (exact) row.append(element("div", exact, "muted"));
    if (model.alias) row.append(element("div", ["Alias · " + model.alias, alias].filter(Boolean).join(" · ")));
    return row;
  }));
  if (!saved.length) list.textContent = "No previous models are missing.";
}
historyControl.addEventListener("click", () => { historyDialog.showModal(); renderModelHistory(); });

function renderServingModels() {
  if (route.node && !networkView) return;
  const all = servingModels();
  const query = document.querySelector("#model-search").value.trim().toLowerCase(), mode = document.querySelector("#model-residency").value;
  const matching = matchingModels(all, query, mode, capabilityFilters);
  if (!matching.some(({ item }) => item.id === servingModel))
    servingModel = matching.find(({ item }) => item.endpointId === servingProvider)?.item.id ?? matching[0]?.item.id ?? null;
  const selected = matching.find(({ item }) => item.id === servingModel)?.item;
  const list = document.querySelector("#deployment-list");
  const counts = new Map();
  const rowName = item => item.endpointId + ":" + inventoryName(item);
  for (const item of all) {
    const name = rowName(item); counts.set(name, (counts.get(name) || 0) + 1);
  }
  const rows = matching.map(({ item, keys, state }) => inventoryRow(item, keys, state, counts.get(rowName(item)) > 1));
  if (!rows.length) {
    const empty = list.querySelector(".inventory-empty") || element("p", "", "inventory-empty muted");
    empty.textContent = all.length ? "No models match these filters." : selectedProvider()?.pendingRegistration ? "Approve the connection to see its inventory." :
      selectedProvider() ? "No providers on this computer have reported models." : "Connect a provider to see its inventory.";
    rows.push(empty);
  }
  if (rows.length !== list.childElementCount || rows.some((row, i) => list.children[i] !== row)) {
    const hadFocus = list.contains(document.activeElement);
    list.replaceChildren(...rows);
    const active = list.querySelector("[aria-pressed=true]");
    if (hadFocus) (active || document.querySelector("#model-search")).focus({ preventScroll: true });
    if (active && !list.closest("[hidden]")) {
      const box = list.getBoundingClientRect(), row = active.getBoundingClientRect();
      if (row.top < box.top) list.scrollTop += row.top - box.top;
      else if (row.bottom > box.bottom) list.scrollTop += row.bottom - box.bottom;
    }
  }
  for (const button of modelCategories.children) button.setAttribute("aria-pressed", String(capabilityFilters.has(button.dataset.category)));
  document.querySelector("#model-count").textContent = matching.length === all.length ? String(all.length) : matching.length + " / " + all.length;
  const ids = new Set(all.map(item => item.id));
  for (const id of inventoryRows.keys()) if (!ids.has(id)) inventoryRows.delete(id);
  const settings = document.querySelector("#selected-settings");
  const card = selected ? renderModelCard(selected) : null;
  if (card && settings.firstElementChild !== card) settings.replaceChildren(card);
  else if (!selected) settings.replaceChildren();
  settings.hidden = !card;
  const measurements = document.querySelector("#selected-measurements");
  measurements.hidden = !selected;
  const measurement = document.querySelector("#measurement-detail");
  const container = route.page === "serving" ? measurements : document.querySelector("#measurements-home");
  if (measurement.parentElement !== container) container.append(measurement);
}
function renderServing() {
  if (!catalogView || (route.node && !networkView)) return;
  const owners = networkView?.localNode ? [networkView.localNode, ...networkView.nodes] : [{ id: "local", name: "This computer" }];
  if (!owners.some(node => node.id === servingNode)) servingNode = owners[0].id;
  const local = localOwner(servingNode);
  selectOptions(document.querySelector("#serving-node"), owners.map(node => [node.id, `${node.name}${node.id === networkView?.localNode?.id ? " · This computer" : ""}`]), servingNode);
  const endpoints = local ? localProviders() : (networkView?.providerIntents || []).filter(item => item.owner === servingNode);
  if (!endpoints.some(item => item.id === servingProvider)) servingProvider = endpoints[0]?.id || null;
  selectOptions(document.querySelector("#serving-provider"), endpoints.map(item => [item.id, `${profileNames[item.profile]} · ${item.address}`]), servingProvider);
  document.querySelector("#serving-scope").textContent = local ? networkView?.identity
    ? "Model configuration is shared across your network. Provider credentials, process permissions and qualification stay on this computer."
    : "This computer · Provider configuration, models and qualification are local until you join a network."
    : "Requested configuration for the selected computer · Local permissions and qualification must be set there.";
  document.querySelector(".serving-quick").hidden = !local;
  document.querySelector("#local-placement").hidden = !local || !(catalogView.models.length || catalogView.selected || selectionWriter?.pending);
  renderProvider(); renderServingModels(); renderModelHistory();
  if (typeof renderQualification === "function") renderQualification();
  renderAliasScope();
}
async function loadProviders(force = false) {
  if (catalogLoading) { if (!force) return catalogLoading; await catalogLoading; }
  catalogLoading = (async () => {
    catalogView = await api("providers");
    const warning = document.querySelector("#providers-recovery"); warning.textContent = catalogView.recoveryWarning || ""; warning.hidden = !catalogView.recoveryWarning;
    const input = document.querySelector("#local-selection");
    selectOptions(input, [["", "Automatic placement"], ...catalogView.models.filter(model => model.eligible || model.id === catalogView.selected || model.id === selectionWriter?.value.id).map(model => [model.id, model.alias || model.providerIdentifiers?.[0] || model.model.displayName])], selectionWriter?.pending ? selectionWriter.value.id : catalogView.selected || "");
    selectionWriter = recordWriter("selection", { value: { id: catalogView.selected || "" }, label: "Local model preference", page: "serving",
      write: async ({ changes }) => { await api("providers/selection", { id: changes.id || null }); return { id: (await api("providers")).selected || "" }; } });
    bindPreferences(selectionWriter, input.parentElement, document.querySelector("#selection-status"), { inputs: () => [input] });
    renderServing();
  })().finally(() => { catalogLoading = null; });
  return catalogLoading;
}
document.querySelector("#provider-add").addEventListener("click", () => { addingProvider = true; renderProvider(); providerForm.elements.profile.focus(); });
document.querySelector("#provider-refresh").addEventListener("click", event => providerAction(event.currentTarget, "Refreshing catalog…", () => api("providers/refresh", { id: servingProvider }), "Catalog refreshed."));
document.querySelector("#serving-node").addEventListener("change", event => { servingNode = event.target.value; servingProvider = null; servingModel = null; addingProvider = false; renderServing(); });
document.querySelector("#serving-provider").addEventListener("change", event => {
  servingProvider = event.target.value; addingProvider = false; servingModel = null; renderServing();
  inventoryRows.get(servingModel)?.scrollIntoView({ block: "nearest" });
});
document.querySelector("#model-search").addEventListener("input", () => { renderServingModels(); renderQualification(); });
document.querySelector("#model-residency").addEventListener("change", () => { renderServingModels(); renderQualification(); });
document.querySelector("#inventory-expand").addEventListener("click", toggleInventory);
document.querySelector("#provider-toggle").addEventListener("click", event => {
  const panel = document.querySelector("#provider-fields");
  panel.hidden = !panel.hidden; event.currentTarget.setAttribute("aria-expanded", String(!panel.hidden));
});
for (const [key, [icon, label]] of Object.entries(capabilities)) {
  const button = action("", () => {
    if (capabilityFilters.has(key)) capabilityFilters.delete(key); else capabilityFilters.add(key);
    renderServingModels(); renderQualification();
  });
  button.className = "quiet icon-control"; button.title = label; button.setAttribute("aria-label", label);
  button.dataset.category = key; button.append(glyph(icon)); modelCategories.append(button);
}
const guide = document.querySelector("#glyph-guide");
for (const [icon, label] of [...Object.values(capabilities), ...Object.entries(residencyNames), ["lm-link", "LM Link"]]) {
  const entry = element("span"); entry.append(glyph(icon), label); guide.append(entry);
}
document.querySelector("#inventory-help").addEventListener("click", event => {
  guide.hidden = !guide.hidden; event.currentTarget.setAttribute("aria-expanded", String(!guide.hidden));
});
document.querySelector("#deployment-list").addEventListener("keydown", event => {
  const buttons = [...event.currentTarget.querySelectorAll("button")], i = buttons.indexOf(event.target);
  if (i < 0 || !["ArrowDown", "ArrowUp", "ArrowLeft", "ArrowRight", "Home", "End"].includes(event.key)) return;
  event.preventDefault();
  const next = event.key === "Home" ? 0 : event.key === "End" ? buttons.length - 1 :
    Math.min(buttons.length - 1, Math.max(0, i + (["ArrowDown", "ArrowRight"].includes(event.key) ? 1 : -1)));
  buttons[next].focus();
});
for (const [id, enabled] of [["model-serve-all", true], ["model-serve-none", false]]) {
  document.querySelector(`#${id}`).addEventListener("click", event => perform(event.currentTarget, document.querySelector("#catalog-status"), async () => {
    await api(`providers/${servingProvider}/serving`, { enabled });
    await loadProviders(true); await Promise.allSettled([loadNetwork(), loadResources()]);
    return enabled ? "Serving enabled for all models on this provider." : "Serving disabled for all models on this provider.";
  }));
}
document.addEventListener("mango:route", event => {
  if (event.detail.page !== "serving") providerForm.elements.token.value = "";
  if (event.detail.group !== "serving") return;
  if (event.detail.node) { servingNode = event.detail.node; servingProvider = event.detail.provider; servingModel = null; addingProvider = false; }
  if (event.detail.model) {
    servingModel = event.detail.model;
    document.querySelector("#model-search").value = ""; capabilityFilters.clear();
    document.querySelector("#model-residency").value = "";
    if (event.detail.operation) resourceTarget.value = event.detail.model + "/" + event.detail.operation;
    if (document.querySelector(".serving-grid").classList.contains("expanded")) toggleInventory();
  }
  renderServing();
});
document.addEventListener("mango:administration", () => { renderServing(); });

function aliasModels() {
  const alias = aliasRatingForm.elements.alias.value;
  return networkView?.identity ? networkView.models.filter(item => item.alias?.toLowerCase() === alias.toLowerCase()).map(desired => ({ id: desired.deployment, owner: desired.owner, desired }))
    : (catalogView?.models || []).filter(item => item.alias === alias).map(local => ({ id: local.id, owner: "local", local }));
}
function aliasRatingWriter(alias, label, items) {
  if (!alias || !label || !items.length) return null;
  const read = async () => {
    const model = (await api("network")).models.find(item => item.alias?.toLowerCase() === alias.toLowerCase());
    if (!model) throw new Error("This alias is no longer in the network catalog.");
    return { rating: model.aliasRatings?.[label] ?? null };
  };
  return recordWriter(`alias-rating:${JSON.stringify([alias.toLowerCase(), label])}`, {
    value: { rating: items[0].desired.aliasRatings?.[label] ?? null }, label: `${alias} · ${label}`, page: "serving",
    requiresAdmin: () => true, read, write: async ({ baseline, changes }) => {
      await api("providers/ratings", { alias, ratings: { [label]: changes.rating }, expected: { [label]: baseline.rating } });
      return read();
    }, changed: writer => {
      const fields = aliasRatingForm.elements;
      if (fields.alias.value === alias && fields.label.value.trim() === label) feedbackFor(writer, document.querySelector("#alias-feedback"));
    }
  });
}
function renderAliasRating() {
  const fields = aliasRatingForm.elements, items = aliasModels(), label = fields.label.value.trim();
  if (networkView?.identity) {
    const writer = aliasRatingWriter(fields.alias.value, label, items);
    if (document.activeElement !== fields.rating) fields.rating.value = writer?.value.rating ?? "";
    fields.rating.placeholder = "Unrated";
    document.querySelector("#alias-scope").textContent = "Alias ratings apply to the shared name. Each exact model has its own ratings.";
    const feedback = document.querySelector("#alias-feedback");
    if (writer) feedbackFor(writer, feedback);
    else feedback.textContent = "Choose an alias and a capability.";
    return;
  }
  const values = items.map(item => modelWriter(item).value.ratings?.[label] ?? null);
  const mixed = values.some(value => value !== values[0]);
  if (document.activeElement !== fields.rating) fields.rating.value = mixed ? "" : values[0] ?? "";
  fields.rating.placeholder = mixed ? "Mixed" : "Unrated";
  document.querySelector("#alias-scope").textContent = `${networkView?.identity ? "Network-wide" : "This computer"} · ${items.length} matching ${items.length === 1 ? "deployment" : "deployments"}. ${mixed ? "Mixed ratings." : ""} Editing the rating updates this capability on every matching deployment. Other ratings are preserved.`;
  const feedback = document.querySelector("#alias-feedback");
  const pending = items.map(modelWriter).filter(writer => writer.pending || writer.state.kind === "error");
  // Keep error and conflict actions attached while the user is interacting with them.
  if (feedback.contains(document.activeElement)) return;
  feedback.replaceChildren(...(pending.length ? pending.map(writer => { const row = element("div"); row.append(element("strong", writer.label)); const status = element("p"); feedbackFor(writer, status); row.append(status); return row; }) : [element("span", label && items.length ? "Up to date" : "Choose a capability to see its current rating.")]));
}
function renderAliasScope() {
  const shared = !!networkView?.identity;
  const models = shared ? networkView.models : catalogView?.models || [];
  selectOptions(aliasRatingForm.elements.alias, [...new Set(models.map(item => item.alias).filter(Boolean))].sort().map(alias => [alias, alias]), aliasRatingForm.elements.alias.value);
  renderAliasRating();
}
aliasRatingForm.addEventListener("submit", event => event.preventDefault());
aliasRatingForm.elements.alias.addEventListener("change", renderAliasRating);
aliasRatingForm.elements.label.addEventListener("input", renderAliasRating);
aliasRatingForm.elements.rating.addEventListener("input", event => {
  if (event.isComposing) return;
  const fields = aliasRatingForm.elements;
  if (!aliasRatingForm.checkValidity() || !fields.label.value.trim()) { document.querySelector("#alias-feedback").textContent = "Choose an alias and enter a capability label and a rating from 0 to 5, or leave the rating blank."; return; }
  if (networkView?.identity) {
    aliasRatingWriter(fields.alias.value, fields.label.value.trim(), aliasModels())?.change("rating", inputValue(fields.rating));
    return;
  }
  for (const item of aliasModels()) {
    const writer = modelWriter(item);
    writer.change("ratings", { ...writer.value.ratings, [fields.label.value.trim()]: inputValue(fields.rating) });
  }
  renderAliasRating();
});
aliasRatingForm.elements.rating.addEventListener("blur", () => {
  const fields = aliasRatingForm.elements, items = aliasModels();
  if (networkView?.identity) aliasRatingWriter(fields.alias.value, fields.label.value.trim(), items)?.flush();
  else for (const item of items) modelWriter(item).flush();
});
