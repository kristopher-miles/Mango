"use strict";

(() => {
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
  function requestColors() {
    const palette = ["#3984e6", "#e78b22", "#18aa87", "#a472df", "#e45880", "#18a5c9",
      "#99aa27", "#df6241", "#6871db", "#c757ae", "#3bab52", "#c59a20"];
    const colors = new Map();
    return name => {
      if (!name) return null;
      if (!colors.has(name)) {
        const index = colors.size;
        // Step by the golden angle once the standard palette is exhausted.
        colors.set(name, palette[index] ?? `hsl(${index * 137.508 % 360} 65% 52%)`);
      }
      return colors.get(name);
    };
  }
  if (typeof module !== "undefined" && module.exports) { module.exports = { activityPoll, requestColors }; return; }
  const keyColor = requestColors();
  const { NetworkHistory, points, finite } = MangoNetworkHistory;
  const history = new NetworkHistory();
  const ui = id => document.getElementById("activity-" + id);
  const fullTime = new Intl.DateTimeFormat(undefined, { hour: "numeric", minute: "2-digit", second: "2-digit" });
  const axisTime = new Intl.DateTimeFormat(undefined, { hour: "2-digit", minute: "2-digit", second: "2-digit", hour12: false });
  const number = new Intl.NumberFormat(undefined, { maximumFractionDigits: 1 });
  const compact = new Intl.NumberFormat(undefined, { notation: "compact", maximumFractionDigits: 1 });
  const info = {
    running: ["Running", "--green"], waiting: ["Queued", "--gpu"], available: ["Available", "--green"], slots: ["Total", "--ram"],
    prompt: ["Prompt", "--vram"], output: ["Output", "--gpu"], completions: ["Completions", "--ram"],
    cpu: ["CPU", "--cpu"], gpu: ["GPU engine", "--gpu"], ram: ["RAM", "--ram"], used: ["Used", "--vram"], headroom: ["Headroom", "--gpu"]
  };
  const charts = [
    { title: "Request load", unit: "requests", keys: ["running", "waiting"], steps: true },
    { title: "Serving capacity", unit: "slots", keys: ["available", "slots"], steps: true },
    { title: "Token throughput", unit: "tokens/s", keys: ["prompt", "output"] }
  ];
  let latest, layout = "composite", held = null, away = false, error = "", redraw, windowFrames, from, end, inspected;

  function svg(tag, attrs, content) {
    const node = document.createElementNS("http://www.w3.org/2000/svg", tag);
    for (const [key, value] of Object.entries(attrs || {})) node.setAttribute(key, value);
    if (content != null) node.textContent = content;
    return node;
  }
  function valueText(point) {
    return finite(point?.value) ? (point.partial ? "≥ " : "") + number.format(point.value) : "—";
  }
  function ceiling(n) {
    if (!(n > 0)) return 1;
    const unit = 10 ** Math.floor(Math.log10(n));
    return ([1, 2, 5, 10].find(x => x >= n / unit) || 10) * unit;
  }
  function lastValue(series) {
    return series.findLast(p => p.frameAt <= inspected.at);
  }
  function scaleFor(series) {
    let max = 0;
    for (const line of series) for (const p of line) if (finite(p.value)) max = Math.max(max, p.value);
    return ceiling(max);
  }
  function domain() {
    end = history.frames.at(-1).at;
    from = Math.max(history.frames[0].at, end - Number(ui("window").value) * 1000);
    windowFrames = history.frames.filter(s => s.at >= from);
    if (end === from) from -= 5000;
    if (held != null && !windowFrames.some(s => s.at === held)) held = windowFrames[0].at;
    inspected = held == null ? windowFrames.at(-1) : windowFrames.find(s => s.at === held);
  }

  function plot(def, series, width, height, tiny, max) {
    width = Math.max(tiny ? 60 : 150, width);
    const left = tiny ? 2 : 35, right = width - (tiny ? 3 : 8);
    const top = tiny ? 4 : 6, bottom = height - (tiny ? 4 : 18);
    const x = at => left + (at - from) / (end - from) * (right - left);
    const y = value => bottom - (bottom - top) * Math.min(1, value / max);
    const graph = svg("svg", { viewBox: `0 0 ${width} ${height}`, class: "monitor-plot", role: "img",
      "aria-label": def.title + " over time, " + def.unit + ". " + def.keys.map((k,i) => info[k][0] + " " + valueText(lastValue(series[i]))).join(", ") });
    graph.append(svg("title", {}, def.title + " · " + def.unit));
    const ticks = tiny || max === 1 && def.steps ? [0, max] : [0, def.steps ? Math.floor(max / 2) : max / 2, max];
    for (const value of ticks) {
      const cy = y(value);
      graph.append(svg("line", { x1:left, x2:right, y1:cy, y2:cy, class:"monitor-gridline" }));
      if (!tiny) graph.append(svg("text", { x:left - 6, y:Math.min(bottom + 3, Math.max(9, cy + 3)), "text-anchor":"end" }, compact.format(value)));
    }
    if (!tiny) for (const [fraction, anchor] of [[0, "start"], [.5, "middle"], [1, "end"]]) {
      const cx = left + (right-left) * fraction;
      graph.append(svg("line", { x1:cx, x2:cx, y1:top, y2:bottom, class:"monitor-gridline vertical" }));
      graph.append(svg("text", { x:cx, y:height-2, "text-anchor":anchor }, axisTime.format(from+(end-from)*fraction)));
    }
    if (held != null) graph.append(svg("line", { x1:x(inspected.at), x2:x(inspected.at), y1:top, y2:bottom, class:"monitor-crosshair" }));
    def.keys.forEach((key, i) => {
      const tone = `var(${info[key][1]})`;
      let segment = [], priorPartial, endpoint;
      const flush = () => {
        if (!segment.length) return;
        const first = segment[0], last = segment.at(-1);
        let d = "M" + first.join(",");
        for (const [px, py] of segment.slice(1)) d += def.steps ? " H"+px+" V"+py : " L"+px+","+py;
        if (!i && segment.length > 1)
          graph.append(svg("path", {d:d+" V"+bottom+" H"+first[0]+" Z", fill:tone, opacity:".075"}));
        graph.append(svg("path", {d, fill:"none", stroke:tone, "stroke-width":tiny ? 1.6 : 2,
          "stroke-dasharray":priorPartial ? "2 3" : i === 1 ? "6 3" : i === 2 ? "8 3 2 3" : "none", "stroke-linejoin":"round", "data-series":key}));
        if (segment.length === 1) graph.append(svg("circle", {cx:last[0],cy:last[1],r:tiny ? 1.8 : 2.5,fill:tone}));
        segment = [];
      };
      for (const p of series[i]) {
        if (p.gap || p.partial !== priorPartial || !finite(p.value)) flush();
        if (!finite(p.value) || p.at < from || p.at > end) continue;
        const pt = [+x(p.at).toFixed(1), +y(p.value).toFixed(1)];
        segment.push(pt); priorPartial = p.partial;
        if (p.frameAt <= inspected.at) endpoint = pt;
      }
      flush();
      if (endpoint && finite(lastValue(series[i])?.value))
        graph.append(svg("circle", {cx:endpoint[0],cy:endpoint[1],r:tiny ? 2 : 3,fill:tone,stroke:"var(--surface)","stroke-width":1}));
    });
    if (!tiny) graph.addEventListener("click", event => {
      const box = graph.getBoundingClientRect();
      const fraction = Math.max(0, Math.min(1, ((event.clientX-box.left)/box.width*width-left)/(right-left)));
      const target = from + (end-from)*fraction;
      held = windowFrames.reduce((closest, s) => Math.abs(s.at-target) < Math.abs(closest.at-target) ? s : closest).at;
      render();
    });
    return graph;
  }

  function chart(parent, def, id, { device, max, small = false } = {}) {
    const series = def.keys.map(key => points(windowFrames,id,key,device));
    const section = element("section",null,"monitor-chart" + (small ? " small" : ""));
    const head = element("div",null,"monitor-chart-head"), name = element("h3",def.title);
    name.append(element("small",def.unit));
    const legend = element("div",null,"monitor-legend");
    def.keys.forEach((key,i) => {
      const item = element("span",null,"monitor-key");
      const swatch = element("i"); swatch.style.setProperty("--series",`var(${info[key][1]})`);
      item.append(swatch,element("span",info[key][0]),element("b",valueText(lastValue(series[i]))));
      legend.append(item);
    });
    head.append(name,legend);
    section.append(head);
    parent.append(section);
    const height = small ? Math.round(Math.max(46, Math.min(100, section.clientWidth * .17))) : 86;
    const graph = plot(def,series,section.clientWidth,height,false,max || scaleFor(series));
    section.append(graph);
  }
  function options(select, entries, fallback) {
    const key = JSON.stringify(entries);
    if (select.dataset.choices === key) return;
    const current = select.value;
    select.replaceChildren(...entries.map(([value,label]) => new Option(label,value)));
    select.value = entries.some(([v])=>v===current) ? current : fallback;
    select.dataset.choices = key;
  }
  function renderHeader() {
    const {nodes, missing} = latest;
    setText(ui("coverage"), `${nodes.length} / ${nodes.length+missing.length} nodes reporting`);
    ui("coverage").dataset.partial = String(!!error || !!missing.length);
    const notice = [error,missing.length && "Missing reports · " + missing.map(n=>n.name||n.id).join(", "),
      nodes.some(n=>n.historyTruncated) && "Recent request history is incomplete."].filter(Boolean).join("   ");
    setText(ui("notice"),notice); ui("notice").hidden = !notice;
    const slider = ui("cursor");
    slider.max = windowFrames.length-1; slider.value = windowFrames.indexOf(inspected); slider.disabled = windowFrames.length < 2;
    slider.setAttribute("aria-valuetext",fullTime.format(inspected.at));
    setText(ui("time"),fullTime.format(inspected.at)); ui("time").dateTime = new Date(inspected.at).toISOString();
    ui("live").setAttribute("aria-pressed",String(held==null));
    ui("composite").hidden = layout!=="composite"; ui("split").hidden = layout!=="split";
  }

  function sortedNodes() {
    return [...latest.nodes].sort((a,b)=>Number(a.role==="leech")-Number(b.role==="leech") || (a.name||a.id).localeCompare(b.name||b.id));
  }
  function compareCards(nodes, rows) {
    const grid = ui("comparison"), metric = ui("compare-metric").value;
    const series = nodes.map(n => points(windowFrames,n.id,metric));
    const max = scaleFor(series), focused = document.activeElement?.dataset?.node;
    const selected = ui("scope").value, buttons = nodes.map((node,i) => {
      const button = element("button",null,"monitor-preview");
      button.type="button"; button.dataset.node=node.id; button.setAttribute("aria-pressed",String(selected===node.id));
      button.setAttribute("aria-label",`Inspect ${node.name} on the serving timeline`);
      const inbound = rows.find(row => row.node.id === node.id && row.request.state !== "completed");
      const direction = node.role === "leech" ? "Ingress" : inbound ? `From ${inbound.origin}` : "No active requests";
      button.append(element("strong", node.name || node.id),
        element("span", node.role === "leech" ? "Leech" : node.accepting ? "Accepting" : "Paused"),
        element("small", direction, "preview-route"), element("b", valueText(lastValue(series[i]))));
      button.addEventListener("click",()=>{ ui("scope").value=node.id; ui("resource-node").value=node.id; render(); });
      return button;
    });
    grid.replaceChildren(...buttons);
    const def = { title: ui("compare-metric").selectedOptions[0].text, unit: ui("compare-metric").selectedOptions[0].text, keys:[metric], steps:["running","waiting","available"].includes(metric) };
    buttons.forEach((button,i)=>button.append(plot(def,[series[i]],button.clientWidth-20,35,true,max)));
    if (focused) buttons.find(b=>b.dataset.node===focused)?.focus({preventScroll:true});
    if (!buttons.length) grid.append(element("p","No nodes reported.","monitor-note"));
  }

  function renderResources(nodes) {
    const select = ui("resource-node");
    options(select,[...nodes.map(n=>[n.id,n.name||n.id]),...latest.missing.map(n=>[n.id,(n.name||n.id)+" · missing"])],nodes[0]?.id||latest.missing[0]?.id||"");
    const id=select.value;
    const body = ui("resources"), memory = ui("memory"), devices = ui("device");
    body.replaceChildren(); memory.replaceChildren();
    if (!id) { devices.disabled=true; options(devices,[],""); return; }
    chart(body,{title:"Host utilization",unit:"%",keys:["cpu","gpu","ram"]},id,{max:100});
    const gpus = new Map();
    for (const frame of history.frames) for (const [key,gpu] of frame.nodes.get(id)?.devices || []) gpus.set(key,gpu);
    const entries = [...gpus].map(([id,gpu]) => {
      const duplicate = [...gpus.values()].filter(g=>g.name===gpu.name).length>1;
      return [id,(gpu.name||"GPU") + (duplicate ? " · "+id : "")];
    });
    options(devices,entries,entries[0]?.[0]||""); devices.disabled = !entries.length;
    if (!entries.length) {memory.append(element("p","No identified GPU reading from this node.","monitor-note"));return;}
    const gpu = gpus.get(devices.value);
    chart(memory,{title:"Device memory",unit:"GiB",keys:["used","headroom"]},id,{device:devices.value,max:gpu?.total>0 ? gpu.total / 2**30 : undefined});
    if (gpu?.total>0) memory.append(element("p",number.format(gpu.total/2**30)+" GiB on this device · headroom after reserves","monitor-note"));
  }

  function requestRows(nodes) {
    const names = new Map([...latest.missing,...nodes].map(n=>[n.id,n.name||n.id]));
    return nodes.flatMap(node=>(node.requests||[]).map(request=>({node,request,origin:names.get(request.origin) || "Unknown ingress"})))
      .sort((a,b)=>Number(a.request.state==="completed")-Number(b.request.state==="completed") || Date.parse(b.request.at)-Date.parse(a.request.at));
  }
  function pathLabel(tag, text, className) {
    const label = element(tag, text, className);
    label.title = text;
    return label;
  }
  function requestSummary(keyName, model, row) {
    const summary = element("div", null, "monitor-request");
    const color = keyColor(keyName);
    if (color) (row || summary).style.setProperty("--key-color", color);
    const key = pathLabel("strong", keyName || "Key unavailable", "monitor-request-key");
    if (keyName) key.title = "Key: " + keyName;
    summary.append(key, pathLabel("span", model, "monitor-route-model"));
    return summary;
  }
  function renderPaths(nodes,scope,rows) {
    const relevant=rows.filter(r=>!scope || r.node.id===scope || r.request.origin===scope);
    const paths=ui("paths"), models=ui("models");
    setText(ui("path-title"), held == null ? "Request paths" : "Latest request paths");
    setText(ui("model-title"), held == null ? "Loaded models" : "Models loaded now");
    const active=relevant.filter(r=>r.request.state!=="completed").length;
    setText(ui("path-count"),active+" active · "+relevant.length+" reported");
    paths.replaceChildren(...relevant.slice(0,32).map(({node,request,origin})=>{
      const row=element("div",null,"monitor-route"), route=element("div",null,"monitor-route-name");
      route.append(pathLabel("span",origin),element("span","→","monitor-direction"),pathLabel("span",node.name||node.id));
      const state=element("small",request.state||"unknown","monitor-state"); state.dataset.state=request.state;
      row.append(requestSummary(request.keyName,request.model||"Unknown model",row),state,route);
      if(Number.isFinite(Date.parse(request.at)))row.append(element("time",fullTime.format(new Date(request.at))));
      return row;
    }));
    if(!relevant.length)paths.append(element("p","No recent request paths reported.","monitor-note"));
    if(relevant.length>32)paths.append(element("p","Showing the first 32 reported paths.","monitor-note"));
    const visible=scope ? nodes.filter(n=>n.id===scope) : nodes;
    models.replaceChildren(...visible.filter(n=>n.loadedModels?.length).map(n=>{
      const line=element("div");line.append(element("strong",n.name||n.id),element("span",n.loadedModels.join(" · ")));return line;
    }));
    if(!models.childElementCount)models.append(element("p",visible.some(n=>!Array.isArray(n.loadedModels)) ? "Loaded models unreported." : "No loaded models reported.","monitor-note"));
  }

  function splitTiles(nodes, rows) {
    const grid=ui("tiles"), contributors=nodes.filter(n=>n.role!=="leech");
    const prevFocus=document.activeElement?.closest("article")?.dataset.node;
    const scrolls=new Map([...grid.children].map(c=>[c.dataset.node,c.scrollTop]));
    setText(ui("split-count"),contributors.length+" reporting");
    grid.replaceChildren();
    const scales=charts.map(def=>{
      let max=0;
      for(const n of contributors) for(const key of def.keys) max=Math.max(max,scaleFor([points(windowFrames,n.id,key)]));
      return max;
    });
    const tiles=contributors.map(node=>{
      const tile=element("article",null,"monitor-tile");
      tile.dataset.node=node.id; tile.tabIndex=0; tile.setAttribute("aria-label",node.name||node.id);
      const header=element("header");
      header.append(element("h3",node.name||node.id),element("small",node.accepting ? "Accepting" : "Paused","monitor-state"));
      tile.append(header);
      return tile;
    });
    grid.append(...tiles);
    contributors.forEach((node,index)=>{
      const tile=tiles[index];
      charts.forEach((def,i)=>chart(tile,def,node.id,{small:true,max:scales[i]}));
      tile.append(element("p","Models · "+(node.loadedModels?.join(" · ") || (node.loadedModels ? "None loaded" : "Unreported")),"monitor-tile-detail"));
      const inbound=rows.find(r=>r.node.id===node.id);
      if(inbound){
        const {origin,request}=inbound;
        const summary=requestSummary(request.keyName,origin+" → "+(request.model||"Unknown model"));
        summary.append(element("small",request.state,"monitor-state"));
        tile.append(summary);
      }
      if(node.pauseReason)tile.append(element("p",node.pauseReason,"monitor-note"));
      tile.scrollTop=scrolls.get(node.id)||0;
      if(prevFocus===node.id)tile.focus({preventScroll:true});
    });
    if(!contributors.length)grid.append(element("p","No contributing nodes reported.","monitor-note"));
  }

  function render() {
    if(!latest || away || document.hidden || route.page!=="activity")return;
    ui("board").hidden=false;
    domain();renderHeader();
    const nodes=sortedNodes(), rows=requestRows(nodes);
    if(layout==="split"){splitTiles(nodes,rows);return;}
    const scope=ui("scope");
    options(scope,[["","Whole network"],...nodes.map(n=>[n.id,n.name||n.id]),...latest.missing.map(n=>[n.id,(n.name||n.id)+" · missing"])],"");
    const trends=ui("trends"); trends.replaceChildren();
    charts.forEach(def=>chart(trends,def,scope.value||null));
    const foot = windowFrames.length===1 ? "First observation. Rates need two consecutive reports." :
      windowFrames.length+" observations · "+axisTime.format(windowFrames[0].at)+"–"+axisTime.format(end);
    setText(ui("sample-note"),foot+" · Token rates use completed requests. Dotted traces show partial totals.");
    renderResources(nodes); compareCards(nodes,rows); renderPaths(nodes,scope.value,rows);
  }
  function choice(id,handler=render){ui(id).addEventListener("change",handler);}
  choice("scope",()=>{if(ui("scope").value)ui("resource-node").value=ui("scope").value;render();});
  for(const id of ["resource-node","device","window","compare-metric"])choice(id);
  ui("cursor").addEventListener("input",()=>{held=windowFrames[Number(ui("cursor").value)].at;render();});
  ui("live").addEventListener("click",()=>{held=null;render();});
  const layoutButtons=document.querySelectorAll("[data-activity-layout]");
  ui("tiles").addEventListener("keydown", event => {
    const tile = event.target.closest(".monitor-tile");
    if (!tile || tile.scrollHeight <= tile.clientHeight || !["Home", "End"].includes(event.key)) return;
    event.preventDefault();
    tile.scrollTop = event.key === "Home" ? 0 : tile.scrollHeight;
  });
  for(const button of layoutButtons)button.addEventListener("click",()=>{
    layout=button.dataset.activityLayout;
    for(const b of layoutButtons)b.setAttribute("aria-pressed",String(b===button));
    render();
  });
  const interval=()=>view?.settings.activityRefreshSeconds??5;
  const visible=()=>!away && !document.hidden && !localSessionEnded && route.page==="activity";
  const sync=activityPoll({visible,interval,read:signal=>api("network/activity",null,"GET",undefined,signal),
    receive:snapshot=>{if(history.add(snapshot,interval()))latest=snapshot;error="";render();},
    fail:e=>{error=e.message+(latest ? " Showing the last report." : "");history.pause();
      if(latest)render();else {ui("notice").hidden=false;setText(ui("notice"),error);setText(ui("coverage"),"Refresh failed");}}
  });
  function synchronize(){if(!visible())history.pause();sync();}
  document.addEventListener("mango:route",synchronize);
  document.addEventListener("visibilitychange",synchronize);
  addEventListener("pagehide",()=>{away=true;synchronize();});
  addEventListener("pageshow",()=>{away=false;synchronize();});
  let previousWidth;
  new ResizeObserver(([entry])=>{
    if(entry.contentRect.width===previousWidth)return;
    previousWidth=entry.contentRect.width;
    cancelAnimationFrame(redraw); if(visible())redraw=requestAnimationFrame(render);
  }).observe(document.querySelector(".network-activity"));
})();
