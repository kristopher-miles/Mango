"use strict";

function providerIdentifiers(item) { return item.local?.providerIdentifiers ?? item.observed?.providerIdentifiers ?? []; }
const capabilities = {
  chat: ["chat", "Chat"], embeddings: ["embeddings", "Embeddings"], images: ["image", "Image generation"],
  transcription: ["mic", "Transcription"], speech: ["speaker", "Speech"], systemOne: ["bolt", "System One"],
  imageInput: ["eye", "Image input"], audioInput: ["audio", "Audio input"], tools: ["tool", "Function tools"],
  structuredOutput: ["braces", "Structured output"]
};
const residencyNames = { loaded: "Loaded", unloaded: "Unloaded", busy: "Busy", unknown: "Unobserved" };
function modelCapabilities(facts) {
  const keys = new Set(facts?.operations || []);
  if (facts?.inputs?.includes("image")) keys.add("imageInput");
  if (facts?.inputs?.includes("audio")) keys.add("audioInput");
  if (facts?.tools || facts?.clientTools) keys.add("tools");
  if (facts?.structuredOutput) keys.add("structuredOutput");
  return [...keys].filter(key => Object.hasOwn(capabilities, key));
}
function residency(item) {
  if (item.local) return item.local.busy || item.local.instance?.busy ? "busy" : item.local.instance ? "loaded" : "unloaded";
  return item.observed?.busy ? "busy" : item.observed?.loaded == null ? "unknown" : item.observed.loaded ? "loaded" : "unloaded";
}
function inventoryName(item) {
  return item.local?.model.displayName || item.observed?.displayName || providerIdentifiers(item)[0] || item.desired?.alias || item.local?.alias || item.id;
}

function nodeInventory(catalog, network, owner, local, profiles) {
  const report = network?.catalogs.find(entry => entry.node === owner);
  const observed = new Map((report?.models || []).map(item => [item.id, item]));
  const desired = new Map((network?.models || []).filter(item => item.owner === owner).map(item => [item.deployment, item]));
  const endpoints = new Map((network?.providerIntents || []).filter(item => item.owner === owner).map(item => [item.id, item]));
  for (const endpoint of local ? catalog.endpoints : report?.providers || []) {
    if (endpoint.profile) endpoints.set(endpoint.id, endpoint);
  }
  const items = local ? catalog.models.map(item => ({ id: item.id, owner, local: item, desired: desired.get(item.id) }))
    : Array.from(desired, ([id, wanted]) => ({ id, owner, desired: wanted })).filter(item => observed.has(item.id));
  for (const item of items) {
    item.observed = observed.get(item.id);
    item.endpointId = item.local?.endpointId ?? item.observed?.endpoint;
    if (item.endpointId && !endpoints.has(item.endpointId)) endpoints.set(item.endpointId, null);
  }
  // Assign distinct hues before filtering. Provider profiles can repeat on a node.
  const hues = new Map([...endpoints.keys()].sort().map((id, i) => [id, (160 + i * 137) % 360]));
  for (const item of items) {
    const endpoint = endpoints.get(item.endpointId);
    item.providerHue = hues.get(item.endpointId);
    item.providerLabel = endpoint ? [profiles[endpoint.profile] || "Provider", endpoint.address?.replace(/^https?:\/\//, "")].filter(Boolean).join(" · ")
      : item.endpointId ? "Provider " + item.endpointId.slice(0, 8) : "Provider unobserved";
  }
  return items;
}

function modalityKey(model) {
  if (!model?.inputs?.length || !model.outputs?.length) return null;
  const normalized = values => [...new Set(values.map(value => value.toLowerCase()))].sort();
  return JSON.stringify([normalized(model.inputs), normalized(model.outputs)]);
}

function matchingAliases(target, catalog, network) {
  const key = modalityKey(target);
  if (!key) return [];
  const matches = new Map();
  function consider(alias, model) {
    if (alias && modalityKey(model) === key && !matches.has(alias.toLowerCase())) matches.set(alias.toLowerCase(), alias);
  }
  const local = new Map(catalog.models.map(item => [item.id, item]));
  const shared = new Map((network?.models || []).map(model => [model.owner + ":" + model.deployment, model]));
  for (const item of local.values()) {
    const desired = shared.get(network?.localNode?.id + ":" + item.id);
    consider(desired ? desired.alias : item.alias, item.model);
  }
  for (const report of network?.catalogs || []) {
    for (const model of report.models) {
      if (report.node === network.localNode?.id && local.has(model.id)) continue;
      const desired = shared.get(report.node + ":" + model.id);
      if (desired) consider(desired.alias, model);
    }
  }
  return [...matches.values()].sort((a, b) => a.localeCompare(b, undefined, { numeric: true }));
}

function matchingModels(items, query, mode, filters) {
  const matching = [], selected = [...filters];
  for (const item of items) {
    const keys = modelCapabilities(item.local?.model || item.observed), state = residency(item);
    if (query && ![inventoryName(item), item.desired?.alias, item.local?.alias, item.providerLabel, ...providerIdentifiers(item), item.id].filter(Boolean).join(" ").toLowerCase().includes(query)) continue;
    if (mode && mode !== state && !(mode === "loaded" && state === "busy")) continue;
    if (selected.every(key => keys.includes(key))) matching.push({ item, keys, state });
  }
  return matching;
}

if (typeof module !== "undefined" && module.exports) module.exports = { matchingModels, inventoryName, nodeInventory, matchingAliases };
