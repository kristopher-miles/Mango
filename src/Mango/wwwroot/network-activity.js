"use strict";

(() => {
  const count = new Intl.NumberFormat();
  const time = new Intl.DateTimeFormat(undefined, { hour: "numeric", minute: "2-digit", second: "2-digit" });
  const states = ["running", "loading", "waiting", "completed"];
  const known = value => Number.isFinite(value) && value >= 0;
  const plural = (n, word) => `${count.format(n)} ${word}${n === 1 ? "" : "s"}`;

  function sum(values) {
    const numbers = values.filter(known);
    return { value: numbers.length ? numbers.reduce((a, b) => a + b, 0) : null,
      partial: numbers.length < values.length };
  }
  function valueText(metric, format = n => count.format(n)) {
    return metric.value === null ? "—" : (metric.partial ? "≥ " : "") + format(metric.value);
  }
  function memory(bytes) {
    const gib = bytes >= 2 ** 30;
    return (bytes / (gib ? 2 ** 30 : 2 ** 20)).toLocaleString(undefined, { maximumFractionDigits: 1 }) + (gib ? " GiB" : " MiB");
  }
  function totals(nodes) {
    const contributors = nodes.filter(node => node.role !== "leech");
    const devices = contributors.flatMap(node => node.vram?.length ? node.vram : [null]);
    const models = new Map();
    for (const node of nodes) for (const name of new Set(node.loadedModels || []))
      models.set(name, (models.get(name) || 0) + 1);
    return {
      available: sum(nodes.map(node => node.role === "leech" ? 0 : node.availableSlots)),
      slots: sum(nodes.map(node => node.role === "leech" ? 0 : node.servingSlots)),
      headroom: sum(devices.map(gpu => gpu?.availableBytes)),
      vram: sum(devices.map(gpu => gpu?.totalBytes)),
      prompt: sum(nodes.map(node => node.promptTokensLast10Minutes)),
      output: sum(nodes.map(node => node.outputTokensLast10Minutes)),
      models, modelsUnknown: nodes.some(node => !Array.isArray(node.loadedModels))
    };
  }

  function traffic(nodes, missing) {
    const names = new Map([...missing, ...nodes].map(node => [node.id, node.name]));
    const routes = new Map(), byNode = new Map(nodes.map(node => [node.id, []]));
    for (const node of nodes) for (const request of node.requests || []) {
      const origin = names.get(request.origin) || (!request.origin || /^0{8}-0{4}-0{4}-0{4}-0{12}$/.test(request.origin)
        ? "Unknown ingress" : `Node ${request.origin.slice(0, 8)}`);
      const key = request.origin + "/" + node.id;
      if (!routes.has(key)) routes.set(key, { origin, destination: node.name, states: {}, active: 0, at: 0 });
      const route = routes.get(key);
      route.states[request.state] = (route.states[request.state] || 0) + 1;
      if (request.state !== "completed") route.active++;
      const at = Date.parse(request.at) || 0;
      route.at = Math.max(route.at, at);
      byNode.get(node.id).push({ request, peer: origin, incoming: true, at });
      if (request.origin !== node.id) byNode.get(request.origin)?.push({ request, peer: node.name, incoming: false, at });
    }
    for (const rows of byNode.values()) rows.sort((a, b) =>
      Number(a.request.state === "completed") - Number(b.request.state === "completed") || b.at - a.at);
    return { routes: [...routes.values()].sort((a, b) => b.active - a.active || b.at - a.at), byNode };
  }

  // Keep the old flight until its cancellation settles, including during rapid tab switches.
  function activityPoll({ visible, interval, read, receive, fail, schedule = setTimeout, cancel = clearTimeout }) {
    let timer, flight;
    async function update() {
      timer = null;
      if (flight || !visible()) return;
      const controller = new AbortController();
      flight = controller;
      try {
        const snapshot = await read(controller.signal);
        if (!controller.signal.aborted && visible()) receive(snapshot);
      } catch (error) {
        if (!controller.signal.aborted && visible()) fail(error);
      } finally {
        flight = null;
        if (visible()) timer = schedule(update, controller.signal.aborted ? 0 : interval() * 1000);
      }
    }
    return () => {
      if (!visible()) {
        cancel(timer);
        timer = null;
        flight?.abort();
      } else if (!flight && timer == null) void update();
    };
  }
  if (typeof module !== "undefined" && module.exports) {
    module.exports = { totals, traffic, activityPoll };
    return;
  }

  const ui = id => document.getElementById("activity-" + id);
  const cards = new Map();
  let latest, layout = "composite", signature, away = false, refreshError = "";
  const buttonGroup = document.querySelectorAll("[data-activity-layout]");

  function metric(label, value, caption, icon, ratio, tone) {
    const cell = element("div", null, "activity-metric " + tone);
    const name = element("div", null, "activity-metric-label");
    name.append(glyph(icon), element("span", label));
    cell.append(name, element("strong", value), element("small", caption));
    if (ratio != null && Number.isFinite(ratio)) cell.append(meter(ratio));
    return cell;
  }
  function meter(ratio) {
    const bar = element("meter");
    bar.min = 0; bar.max = 1; bar.value = ratio;
    bar.setAttribute("aria-hidden", "true");
    return bar;
  }
  function ratio(n, d) {
    return n.partial || d.partial || n.value === null || !d.value ? null : n.value / d.value;
  }
  function modelList(parent, names, unknown = false) {
    const items = [...names].sort(([a], [b]) => a.localeCompare(b)).map(([name, amount]) => {
      const chip = element("span", name, "activity-model");
      if (amount > 1) chip.append(element("small", plural(amount, "node")));
      return chip;
    });
    if (unknown) items.push(element("span", items.length ? "Other models unreported" : "Unreported", "muted"));
    else if (!items.length) items.push(element("span", "None loaded", "muted"));
    parent.replaceChildren(...items);
  }
  function renderCapacity(snapshot, nodes) {
    const t = totals(nodes);
    const slotCaption = nodes.every(node => node.role === "leech") ? "No contributing nodes" : "Available / total";
    const first = ui("first-class");
    first.textContent = known(snapshot.openFirstClassNodes) && known(snapshot.firstClassNodes)
      ? `${snapshot.openFirstClassNodes} of ${snapshot.firstClassNodes} first-class nodes open` : "";
    first.title = `Accepting nodes with an eligible text or image model rated ${snapshot.minimumRating ?? "—"}/5 or higher. Open nodes have no running requests and no service in the last five minutes.`;
    ui("metrics").replaceChildren(
      metric("Serving slots", `${valueText(t.available)} / ${valueText(t.slots)}`, slotCaption, "provider", ratio(t.available, t.slots), "slots"),
      metric("VRAM headroom", valueText(t.headroom, memory), t.headroom.value === null ? "No device reading" :
        (t.headroom.partial ? "Known devices · after reserves" : "After reserves"), "loaded", ratio(t.headroom, t.vram), "vram"),
      metric("Prompt tokens", valueText(t.prompt), "Reported · last 10 min", "token-in", null, "prompt"),
      metric("Output tokens", valueText(t.output), "Reported · last 10 min", "token-out", null, "output"));
    modelList(ui("models"), t.models, t.modelsUnknown);
  }

  function renderFlow(routes, unknown) {
    const flow = ui("flow");
    flow.previousElementSibling.hidden = !routes.length;
    if (!routes.length) {
      flow.replaceChildren(element("p", unknown ? "Request flow is unreported." : "No request traffic reported in the last 10 minutes.", "activity-empty"));
      return;
    }
    flow.replaceChildren(...routes.map(route => {
      const row = element("div", null, "activity-lane");
      const source = element("span", route.origin, "activity-endpoint");
      source.prepend(glyph("network"));
      const destination = element("span", route.destination, "activity-endpoint");
      destination.prepend(glyph("provider"));
      const line = element("span", null, "activity-connector");
      line.dataset.active = String(route.active > 0);
      const labels = states.filter(s => route.states[s]).map(s => `${route.states[s]} ${s}`).join(" · ");
      line.append(element("span", labels));
      row.append(source, element("span", " to ", "sr-only"), line, destination);
      return row;
    }));
  }

  function requestLine({ request, peer, incoming }) {
    const row = element("li", null, "activity-request");
    row.dataset.state = request.state;
    const direction = incoming ? "From" : "To";
    row.append(element("strong", request.model || "Unknown model"),
      element("span", request.state, "activity-request-state"), element("small", `${direction} ${peer}`));
    return row;
  }
  function renderCard(node, rows, split) {
    const parts = [];
    const heading = element("div", null, "activity-card-heading");
    const name = element("h3", node.name || "Unnamed node");
    const status = node.role === "leech" ? "Leech" : node.accepting == null ? "Unobserved" : node.accepting ? "Accepting" : "Paused";
    const badge = element("span", status, "activity-state");
    badge.dataset.state = status.toLowerCase();
    heading.append(name, badge);
    parts.push(heading);
    if (node.pauseReason) parts.push(element("p", node.pauseReason, "activity-reason"));
    const t = totals([node]);
    const stats = element("dl", null, "activity-card-stats");
    function stat(title, value, fraction) {
      const pair = element("div");
      pair.append(element("dt", title), element("dd", value));
      if (fraction != null) pair.lastChild.append(meter(fraction));
      stats.append(pair);
    }
    if (node.role !== "leech") {
      stat("Open / total slots", valueText(t.available) + " / " + valueText(t.slots), ratio(t.available, t.slots));
      stat("VRAM headroom", valueText(t.headroom, memory), ratio(t.headroom, t.vram));
    }
    if (split) {
      stat("Prompt · 10 min", valueText(t.prompt));
      stat("Output · 10 min", valueText(t.output));
    }
    if (stats.childElementCount) parts.push(stats);
    if (split || node.loadedModels?.length) {
      const models = element("div", null, "activity-models");
      modelList(models, t.models, t.modelsUnknown);
      parts.push(element("h4", "Loaded models"), models);
    }
    const counts = [known(node.running) && node.running + " running", known(node.waiting) && node.waiting + " waiting"].filter(Boolean);
    parts.push(element("h4", node.role === "leech" ? "Routed requests" : counts.length ? counts.join(" · ") : "Requests"));
    if (rows.length) {
      const lines = element("ul", null, "activity-request-list");
      lines.append(...(split ? rows : rows.slice(0, 3)).map(requestLine));
      parts.push(lines);
      if (!split && rows.length > 3) parts.push(element("small", `+${count.format(rows.length - 3)} more`, "muted"));
    } else parts.push(element("p", Array.isArray(node.requests) ? "No recent requests" : "Requests unreported", "activity-empty"));
    return parts;
  }

  function renderCards(nodes, byNode, split) {
    const grid = ui("cards");
    grid.classList.toggle("split", split);
    const visible = split ? nodes.filter(node => node.role !== "leech") : nodes;
    ui("nodes-title").textContent = split ? "Contributing nodes" : "Network nodes";
    ui("nodes-count").textContent = plural(visible.length, "node");
    const retained = new Set(visible.map(node => node.id));
    for (const [id, card] of cards) if (!retained.has(id)) { card.remove(); cards.delete(id); }
    if (!visible.length) {
      grid.replaceChildren(element("p", split ? "No contributing nodes reported." : "No nodes reported.", "activity-empty"));
      return;
    }
    if (!cards.size) grid.replaceChildren();
    visible.forEach((node, i) => {
      let card = cards.get(node.id);
      if (!card) {
        card = element("article", null, "activity-card");
        cards.set(node.id, card);
      }
      if (card !== grid.children[i]) grid.insertBefore(card, grid.children[i] || null);
      card.tabIndex = 0;
      card.setAttribute("aria-label", node.name || "Unnamed node");
      const position = card.scrollTop;
      card.replaceChildren(...renderCard(node, byNode.get(node.id), split));
      card.scrollTop = position;
    });
  }

  function render(snapshot, force = false) {
    latest = snapshot;
    const nodes = snapshot.nodes || [], missing = snapshot.missing || [];
    const notices = [];
    if (missing.length) notices.push("No report from " + missing.map(n => n.name || n.id).join(", ") + ". Totals cover reporting nodes.");
    if (nodes.some(node => node.historyTruncated)) notices.push("Recent history is incomplete.");
    if (refreshError) notices.unshift(refreshError);
    showNotice(notices.join(" "));
    const coverage = ui("coverage");
    coverage.textContent = `${nodes.length} of ${plural(nodes.length + missing.length, "node")} reporting`;
    coverage.dataset.live = String(!refreshError);
    const stamp = ui("updated");
    stamp.dateTime = snapshot.observedAt || "";
    stamp.textContent = Number.isFinite(Date.parse(snapshot.observedAt)) ? "Updated " + time.format(new Date(snapshot.observedAt)) : "";
    const key = JSON.stringify(snapshot, (key, value) => key === "observedAt" ? undefined : value);
    if (!force && key === signature) return;
    signature = key;
    const split = layout === "split";
    ui("composite").hidden = split;
    ui("nodes").hidden = false;
    const { routes, byNode } = traffic(nodes, missing);
    if (!split) {
      renderCapacity(snapshot, nodes);
      renderFlow(routes, nodes.some(node => !Array.isArray(node.requests)));
    }
    renderCards(nodes, byNode, split);
  }
  function showNotice(message) {
    setText(ui("notice"), message);
    ui("notice").hidden = !message;
  }
  for (const button of buttonGroup) button.addEventListener("click", () => {
    layout = button.dataset.activityLayout;
    for (const choice of buttonGroup) choice.setAttribute("aria-pressed", String(choice === button));
    if (latest) render(latest, true);
  });
  const sync = activityPoll({
    visible: () => !away && !document.hidden && !localSessionEnded && route.page === "activity",
    interval: () => view?.settings.activityRefreshSeconds ?? 5,
    read: signal => api("network/activity", null, "GET", undefined, signal),
    receive: snapshot => { refreshError = ""; render(snapshot); },
    fail: error => {
      refreshError = [error.message, latest && "Showing the last report."].filter(Boolean).join(" ");
      if (latest) render(latest);
      else {
        ui("coverage").dataset.live = "false";
        setText(ui("coverage"), "Refresh failed");
        showNotice(refreshError);
      }
    }
  });
  document.addEventListener("mango:route", sync);
  document.addEventListener("visibilitychange", sync);
  addEventListener("pagehide", () => { away = true; sync(); });
  addEventListener("pageshow", () => { away = false; sync(); });
})();
