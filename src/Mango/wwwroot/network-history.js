"use strict";

(() => {
  const finite = n => Number.isFinite(n) && n >= 0;
  const measures = ["running", "waiting", "available", "slots", "prompt", "output", "completions"];
  const resources = new Set(["cpu", "gpu", "ram", "used", "headroom"]);
  function rate(node, previous, field, unknownField, seconds, factor = 1) {
    const value = node[field], before = previous?.[field];
    if (!Number.isSafeInteger(value) || !Number.isSafeInteger(before) || value < before || seconds <= 0) return {};
    const nowUnknown = node[unknownField], wasUnknown = previous[unknownField];
    if (unknownField && (!finite(nowUnknown) || !finite(wasUnknown) || nowUnknown < wasUnknown)) return {};
    const partial = !!unknownField && nowUnknown > wasUnknown;
    return { value: partial && before === value ? null : (value - before) * factor / seconds, partial };
  }

  class NetworkHistory {
    constructor() { this.frames = []; this.interrupted = false; }
    pause() { this.interrupted = true; }
    add(snapshot, seconds) {
      const at = Date.parse(snapshot.observedAt), previous = this.frames.at(-1);
      if (!Number.isFinite(at) || previous && previous.at >= at) return false;
      const maxGap = Math.max(15000, seconds * 2500);
      const gap = this.interrupted || !!previous && at - previous.at > maxGap;
      this.interrupted = false;
      const nodes = new Map(), missing = snapshot.missing?.length || 0;
      for (const node of snapshot.nodes || []) {
        const old = previous?.nodes.get(node.id), observed = Date.parse(node.observedAt);
        const elapsed = observed - old?.observed;
        const fresh = Number.isFinite(observed) && (!old || elapsed > 0 || node.counterEpoch !== old.epoch);
        const continuous = !gap && fresh && old?.fresh && node.counterEpoch && node.counterEpoch === old.epoch && elapsed > 0 && elapsed <= maxGap;
        const counters = {};
        for (const key of ["completedRequests", "promptTokensTotal", "outputTokensTotal", "promptTokensUnreported", "outputTokensUnreported"]) counters[key] = node[key];
        const prompt = continuous ? rate(counters, old.counters, "promptTokensTotal", "promptTokensUnreported", elapsed / 1000) : {};
        const output = continuous ? rate(counters, old.counters, "outputTokensTotal", "outputTokensUnreported", elapsed / 1000) : {};
        const completed = continuous ? rate(counters, old.counters, "completedRequests", null, elapsed / 1000, 60) : {};
        const resourceAt = Date.parse(node.resourceObservedAt);
        const devices = new Map();
        for (const device of node.vram || []) if (device.id) devices.set(device.id, {
          name: device.name, total: device.totalBytes, used: device.usedBytes, headroom: device.availableBytes });
        nodes.set(node.id, { name: node.name, observed, fresh, epoch: node.counterEpoch, counters, devices,
          resourceAt: Number.isFinite(resourceAt) && Math.abs(observed - resourceAt) <= maxGap ? resourceAt : null,
          cpu: node.cpuPercent, gpu: node.gpuPercent, ram: finite(node.ramUsedBytes) && node.ramTotalBytes > 0 ? node.ramUsedBytes / node.ramTotalBytes * 100 : null,
          running: node.running, waiting: node.waiting, slots: node.role === "leech" ? 0 : node.servingSlots,
          available: node.role === "leech" ? 0 : node.availableSlots, completions: completed.value,
          prompt: prompt.value, output: output.value, promptPartial: prompt.partial, outputPartial: output.partial });
      }
      const fleet = {};
      for (const key of measures) {
        let total = 0, partial = missing > 0;
        const members = [];
        for (const [id, row] of nodes) {
          if (!row.fresh || !finite(row[key])) { partial = true; continue; }
          total += row[key];
          members.push(id + "/" + (row.epoch || ""));
          partial ||= !!row[key + "Partial"];
        }
        fleet[key] = { value: members.length ? total : null, members: members.sort().join(","), partial };
      }
      this.frames.push({ at, gap, maxGap, nodes, missing, fleet });
      this.frames = this.frames.filter(s => at - s.at <= 600000).slice(-301);
      return true;
    }
  }

  function points(frames, id, key, device) {
    const result = [];
    let lastMembers, lastAt, lastResourceTime;
    for (const frame of frames) {
      const row = frame.nodes.get(id);
      let at = frame.at, value, partial, members;
      if (id == null) {
        ({ value, partial, members } = frame.fleet[key]);
      } else if (resources.has(key)) {
        members = row?.epoch;
        if (row?.resourceAt != null) {
          at = frame.at - Math.max(0, row.observed - row.resourceAt);
          if (row.resourceAt === lastResourceTime && members === lastMembers && !frame.gap && lastAt != null &&
              (key !== "headroom" && key !== "used" || row.devices.has(device))) continue;
          if (lastResourceTime == null || row.resourceAt >= lastResourceTime || members !== lastMembers) {
            const gpu = row.devices.get(device);
            value = key === "used" || key === "headroom" ? (finite(gpu?.[key]) ? gpu[key] / 2 ** 30 : null) : row[key];
          }
        }
      } else if (row?.fresh) {
        members = row.epoch;
        value = row[key]; partial = row[key + "Partial"];
      }
      result.push({ at, frameAt: frame.at, value: finite(value) ? value : null, partial: !!partial,
        gap: frame.gap || members !== lastMembers || lastAt != null && at - lastAt > frame.maxGap });
      lastMembers = members;
      lastAt = finite(value) ? at : null;
      lastResourceTime = row?.resourceAt;
    }
    return result;
  }

  const api = { NetworkHistory, points, finite };
  if (typeof module !== "undefined" && module.exports) module.exports = api;
  else globalThis.MangoNetworkHistory = api;
})();
