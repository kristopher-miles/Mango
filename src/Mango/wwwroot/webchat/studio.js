"use strict";

const $ = selector => document.querySelector(selector);
const website = typeof document !== "undefined" && document.documentElement.hasAttribute("data-website");
const storageKey = "mango.webchat.key";
let libraryName = "mango.webchat", scopes;
const modes = {
  chat: ["Chat", "chat", "Message…", "Send"],
  images: ["Image", "image", "Describe an image…", "Generate"],
  speech: ["Audio", "speaker", "Text to speak…", "Synthesize"],
  transcription: ["Transcribe", "mic", "Attach an audio recording", "Transcribe"],
  systemone: ["Decision", "bolt", "Describe the state…", "Evaluate"],
  embeddings: ["Embed", "embeddings", "Enter the text to embed…", "Embed"]
};
const endpoints = {chat:"chat/completions", images:"images/generations", speech:"audio/speech",
  transcription:"audio/transcriptions", systemone:"systemone", embeddings:"embeddings"};
const mediaHint = "Image and audio outputs expire between visits. Inputs are saved for regeneration.";
const uid = () => Array.from(crypto.getRandomValues(new Uint32Array(4)), n => n.toString(16).padStart(8,"0")).join("");
const mediaMode = mode => mode === "images" || mode === "speech";
const memory = new Map();
let database, key = "", models = [], sessions = [], turns = [], current, files = [], inFlight, browsing = 0;
let samples = [], catalogEpoch = 0, polling = false;
let actionThread;

function node(tag, text, className) {
  const element = document.createElement(tag);
  if (text != null) element.textContent = text;
  if (className) element.className = className;
  return element;
}
function glyph(name) {
  const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
  svg.setAttribute("class","glyph"); svg.setAttribute("aria-hidden","true");
  const use = document.createElementNS(svg.namespaceURI,"use");
  use.setAttribute("href","/glyphs.svg#" + name); svg.append(use); return svg;
}
function button(label, icon, action) {
  const b = node("button", null, "icon"); b.type = "button"; b.title = label; b.setAttribute("aria-label", label);
  b.append(glyph(icon)); b.onclick = action; return b;
}
function notice(message = "") { $("#feedback").textContent = message; }
function storageError(error) { notice("Browser storage: " + error.message); }
function openDb() {
  return new Promise((resolve, reject) => {
    const req = indexedDB.open(libraryName, 2);
    req.onupgradeneeded = () => {
      req.result.createObjectStore("spaces",{keyPath:"session"});
      if (req.result.objectStoreNames.contains("sessions")) return;
      req.result.createObjectStore("sessions", {keyPath:"id"});
      req.result.createObjectStore("turns", {keyPath:"id"}).createIndex("session","session");
    };
    req.onblocked = () => notice("Close older Webchat tabs to upgrade saved chats.");
    req.onsuccess = () => { req.result.onversionchange=()=>req.result.close(); resolve(req.result); };
    req.onerror = () => reject(req.error);
  });
}
function readRows(table, session) {
  return new Promise((resolve, reject) => {
    const store = database.transaction(table).objectStore(table);
    const req = session ? store.index("session").getAll(session) : store.getAll();
    req.onsuccess = () => resolve(req.result); req.onerror = () => reject(req.error);
  });
}
function write(change) {
  return new Promise((resolve, reject) => {
    const tx = database.transaction(["sessions","turns","spaces"],"readwrite");
    tx.oncomplete = resolve; tx.onabort = () => reject(tx.error || new Error("Session changed in another tab."));
    change(tx.objectStore("sessions"), tx.objectStore("turns"), tx);
  });
}
function defaults(mode) {
  return mode === "systemone" ? {questions:[{name:"answer", type:"noul", instructions:"", criteria:[]}]} :
    mode === "images" ? {n:1} : mode === "speech" ? {response_format:"wav"} : {};
}
function draft(mode) {
  return {id:uid(), mode, title:"New " + ({images:"image session",speech:"audio session",systemone:"decision",
    embeddings:"embedding",transcription:"transcription",chat:"chat"}[mode]), model:"", settings:defaults(mode)};
}
function firstDraft() { return draft(Object.keys(modes).find(mode => !scopes || scopes.has(mode))); }
function listModels() {
  return models.filter(m => m.capabilities?.includes(current.mode));
}
function setOptions(select, entries) {
  if (select.options.length === entries.length && entries.every(([label,value],i) =>
    select.options[i].text === label && select.options[i].value === value)) return;
  select.replaceChildren(...entries.map(([label,value]) => new Option(label,value)));
}
function modelControls() {
  const matching = listModels(), select = $("#model");
  if (!current.model) current.model = matching[0]?.id || "";
  const available = matching.map(m => [m.id,m.id]);
  if (!matching.some(m => m.id === current.model))
    available.push([current.model ? current.model + " · unavailable" : key ? "No available model" : "Add an API key", current.model]);
  setOptions(select,available);
  select.value = current.model;
  const efforts = matching.find(m => m.id === current.model)?.reasoning_efforts || [];
  const effort = $("#effort");
  setOptions(effort,[["Effort",""], ...efforts.map(value => [value,value])]);
  effort.value = efforts.includes(current.settings.reasoning_effort) ? current.settings.reasoning_effort : "";
  effort.hidden = current.mode !== "chat" || !efforts.length;
  $("#send").formNoValidate = !key;
  $("#send").disabled = !!inFlight || !database || (!!key && !matching.some(m => m.id === current.model));
  const sendLabel = key ? modes[current.mode][3] : "Add API key";
  $("#send").title = sendLabel; $("#send").setAttribute("aria-label",sendLabel);
  $("#send").replaceChildren(glyph(key ? "send" : "key"));
  $("#model").title = current.model || "Model";
  $("#effort").title = "Reasoning effort" + (effort.value ? " · " + effort.value : "");
  $("#cancel").hidden = inFlight?.turn.session !== current.id;
  toolControls();
  for (const choice of document.querySelectorAll("#new-dialog [data-mode]")) {
    choice.disabled = !!key && !!models.length && !models.some(m => m.capabilities?.includes(choice.dataset.mode));
    choice.title = choice.disabled ? "No available model for " + choice.textContent : choice.textContent;
  }
}
function rail() {
  const rows = [...sessions].sort((a,b) => b.at-a.at);
  if (!current.at) rows.unshift(current);
  $("#sessions").replaceChildren(...rows.map(s => {
    const row = node("div",null,"thread-row");
    const b = button(s.title,modes[s.mode][1],() => {
      if (current.id === s.id) setLibrary(false); else choose(s);
    });
    b.className = "entry"; b.append(node("span",s.title));
    b.setAttribute("aria-current",String(current.id === s.id));
    if (mediaMode(s.mode)) {
      const hint = node("small","◷","hint"); hint.title = mediaHint; hint.tabIndex = 0;
      hint.setAttribute("aria-label", mediaHint); b.append(hint);
    }
    row.append(b);
    if (s.at) row.append(button("Actions for "+s.title,"more",() => {
      actionThread = s;
      $("#rename").disabled = $("#remove").disabled = !!inFlight;
      $("#thread-actions").showModal();
    }));
    return row;
  }));
}
function newThread() {
  $("#new-dialog").showModal();
}
function initThreadChoices() {
  $(".modes").append(...Object.entries(modes).filter(([mode]) => !scopes || scopes.has(mode)).map(([mode,[label,icon]]) => {
    const b = button(label,icon,() => {
      $("#new-dialog").close(); choose(draft(mode));
      (mode === "transcription" ? $("#attach") : $("#prompt")).focus();
    });
    b.className = "mode-choice"; b.dataset.mode = mode; b.append(node("span",label));
    return b;
  }));
}
function setLibrary(open) {
  const restoreFocus = $("#library").contains(document.activeElement);
  $("#library").classList.toggle("open",open);
  $("#scrim").hidden = !open; $("main").inert = open;
  $("#menu").setAttribute("aria-expanded",String(open));
  if (open) $("#new").focus();
  else if (restoreFocus && $("#menu").offsetWidth) $("#menu").focus();
}
async function choose(session) {
  const epoch = ++browsing;
  releasePreviews();
  current = {...session, settings:structuredClone(session.settings)};
  document.body.dataset.mode = current.mode;
  files = []; turns = []; $("#prompt").value = ""; $("#prompt").placeholder = modes[current.mode][2];
  $("#prompt").hidden = current.mode === "transcription";
  $("#prompt").rows = current.mode === "chat" ? 1 : 2;
  $("#attach").hidden = !["chat","systemone","transcription","embeddings"].includes(current.mode);
  $("#upload").multiple = current.mode !== "transcription"; $("#upload").accept = current.mode === "transcription" ? "audio/*" : "";
  setLibrary(false); notice();
  $("#adjust").hidden = current.mode === "embeddings" || current.mode === "chat";
  $("#options").hidden = $("#adjust").hidden || !!session.at; $("#adjust").setAttribute("aria-expanded",String(!$("#options").hidden));
  renderOptions(); modelControls(); rail(); drawFiles();
  $("#turns").replaceChildren(); $("#latest").hidden = true;
  if (session.at) {
    try {
      const rows = await readRows("turns",session.id);
      if (epoch !== browsing) return;
      turns = rows.map(row => inFlight?.turn.id === row.id ? inFlight.turn : row).sort((a,b) => a.at-b.at);
      $("#turns").replaceChildren(...turns.map(turnArticle)); bottom();
    } catch (error) { storageError(error); }
  }
}
function bottom() { $("#scroll").scrollTop = $("#scroll").scrollHeight; }
function nearBottom() {
  const scroll = $("#scroll");
  return scroll.scrollHeight - scroll.clientHeight - scroll.scrollTop <= 2;
}
function renderOptions() {
  const options = $("#options"), s = current.settings; options.replaceChildren();
  function field(label, name, type, constraints = {}, owner = s, parent = options) {
    const wrapper = node("label",label), input = node(Array.isArray(type) ? "select" : "input");
    if (Array.isArray(type)) input.replaceChildren(...type.map(([value,text]) => new Option(text,value)));
    else input.type = type;
    Object.assign(input,constraints); input.name = name; input.value = owner[name] ?? "";
    input.oninput = () => { owner[name] = input.type === "number" && input.value !== "" ? input.valueAsNumber : input.value; };
    wrapper.append(input); parent.append(wrapper); return input;
  }
  if (current.mode === "images") {
    field("Negative prompt","negative_prompt","text").parentElement.className = "wide";
    field("Size","size","text",{placeholder:"Auto",title:"Width × height, for example 512x512",pattern:"(?:auto|[0-9]+x[0-9]+)"});
    field("Outputs","n","number",{min:1,max:8});
    field("Steps","steps","number",{min:1,placeholder:"Auto"});
    field("Guidance","guidance","number",{min:0,step:"any",placeholder:"Auto"});
    field("Seed","seed","number",{step:1,placeholder:"Random"});
  } else if (current.mode === "speech") {
    field("Voice","voice","text",{placeholder:"Default"});
    field("Speed","speed","number",{min:0.01,step:"any",placeholder:"1.0"});
    field("Format","response_format",[["wav","WAV"],["mp3","MP3"],["opus","Opus"],["flac","FLAC"],["aac","AAC"]]);
  } else if (current.mode === "transcription") {
    field("Language","language","text",{placeholder:"Auto"});
  } else if (current.mode === "systemone") {
    for (const [i,q] of s.questions.entries()) {
      const row = node("div",null,"question-row"); options.append(row);
      field("Name","name","text",{required:true},q,row);
      field("Type","type",[["noul","Probability"],["choice","Choice"],["score","Score"]],{},q,row).onchange = renderOptions;
      field("Question","instructions","text",{required:true},q,row);
      if (q.type !== "noul") {
        const criteria = node("div",null,"criteria");
        if (!q.criteria.length) q.criteria = [{name:"a",text:""},{name:"b",text:""}];
        for (const [j,criterion] of q.criteria.entries()) {
          const option = node("div",null,"criterion");
          if (q.type === "choice") field("Option ID","name","text",{required:true},criterion,option);
          field(q.type === "score" ? "Level "+j : "Criterion","text","text",{required:true},criterion,option);
          if (q.criteria.length > 2) option.append(button("Remove criterion","close",() => { q.criteria.splice(j,1); renderOptions(); }));
          criteria.append(option);
        }
        criteria.append(button("Add criterion","add",() => { q.criteria.push({name:"option"+(q.criteria.length+1),text:""}); renderOptions(); }));
        row.append(criteria);
      }
      if (s.questions.length > 1) row.append(button("Remove question","close",() => { s.questions.splice(i,1); renderOptions(); }));
    }
    options.append(button("Add question","add",() => {
      s.questions.push({name:"question"+(s.questions.length+1),type:"noul",instructions:"",criteria:[]}); renderOptions();
    }));
  }
}
function drawFiles() {
  $("#files").replaceChildren(...files.map((f,i) => {
    const b = node("button",f.name+" ×","fact"); b.type = "button"; b.title = "Remove " + f.name;
    b.onclick = () => { files.splice(i,1); drawFiles(); }; return b;
  }));
}
function percent(value) { return value.toLocaleString(undefined,{style:"percent",maximumFractionDigits:1}); }
function meter(value,label) {
  const bar = node("meter"); bar.min = 0; bar.max = 1; bar.value = value;
  bar.setAttribute("aria-label",label); bar.title = String(value); return bar;
}
function turnArticle(t) {
  const article = node("article",null,"turn");
  article.id = "turn-" + t.id;
  const reuse = button("Reuse input","refresh",() => {
    current.model = t.model; current.settings = structuredClone(t.settings); files = [...t.files];
    $("#prompt").value = t.prompt; modelControls(); renderOptions(); drawFiles();
    ($("#prompt").hidden ? $("#attach") : $("#prompt")).focus();
  });
  article.append(node("span","You","sr-only"),node("p",t.prompt,"user-message"));
  const facts = node("div",null,"facts");
  const tags = [...t.files.map(f => f.name),...(t.uploads || []).map(path=>path.split("/").at(-1)),...Object.entries(t.settings)
    .filter(([k,v]) => v !== "" && k !== "questions").map(([k,v]) => k.replaceAll("_"," ")+" · "+v)];
  facts.append(...tags.map(tag => node("span",tag,"fact"))); article.append(facts);
  const footer = node("footer",null,"response-foot");
  footer.append(responseInfo(t),reuse);
  if(t.mode==="chat") {
    facts.append(button("Edit and fork","edit",()=>editMessage(t,true)));
    if(t.actions) {
      const log=node("details",null,"activity-log");
      log.append(node("summary")); article.append(log); drawActivity(t,log);
      const div=node("div",null,"deliveries");article.append(div);renderFiles(t,div);
    }
    const fork=button("Fork conversation","fork",()=>forkThread(t));
    const edit=button("Edit reply","edit",()=>editMessage(t,false));
    fork.hidden=edit.hidden=!t.complete;footer.append(fork,edit);
  }
  if (!mediaMode(t.mode)) {
    const copy = button("Copy response","copy",event => copyResponse(event.currentTarget,t.output));
    copy.hidden = !t.output; footer.append(copy);
  }
  article.append(node("span","Assistant","sr-only"),turnResult(t),footer);
  return article;
}
async function copyResponse(control, output) {
  const value = typeof output === "string" ? output : JSON.stringify(output);
  try {
    if (navigator.clipboard) await navigator.clipboard.writeText(value);
    else {
      const input = node("textarea"); input.className = "sr-only"; input.value = value;
      document.body.append(input); const focus = document.activeElement;
      try { input.select(); if (!document.execCommand("copy")) throw Error(); }
      finally { input.remove(); focus?.focus({preventScroll:true}); }
    }
    control.title = "Copied"; control.setAttribute("aria-label",control.title); control.replaceChildren(glyph("check"));
    setTimeout(() => {
      control.title = "Copy response"; control.setAttribute("aria-label",control.title); control.replaceChildren(glyph("copy"));
    },1600);
  } catch { notice("Copy unavailable. Select the response to copy it."); }
}
function responseInfo(t) {
  const info = node("div",null,"response-info");
  info.append(glyph(modes[t.mode][1]),node("span",t.model));
  if(t.editedAt) {
    const date=new Date(t.editedAt);
    const stamp=node("span","Edited "+date.toLocaleTimeString([],{hour:"2-digit",minute:"2-digit"}));
    stamp.title=date.toLocaleString();info.append(stamp);
  }
  const m = t.metrics;
  if (!m) return info;
  const metric = (text,title) => { const item = node("span",text); item.title = title; info.append(item); };
  if (Number.isFinite(m.elapsedMs)) metric((m.elapsedMs/1000).toLocaleString(undefined,{maximumFractionDigits:1})+" s","Elapsed request time including queue and transfer");
  if (m.tokens != null || m.input != null || m.total != null) {
    const total=m.total ?? (m.tokens!=null && m.input!=null?m.tokens+m.input:null);
    metric((m.partial?"≥ ":"")+(total??m.tokens??m.input).toLocaleString()+(total!=null?" tokens":m.tokens!=null?" tokens out":" tokens in"),
      "Input "+(m.input??"unknown")+" · Output "+(m.tokens??"unknown")+" · Cached "+(m.cached??"unknown")+(m.partial?" · Partial usage":""));
  } else if(t.complete && t.mode==="chat") metric("— tokens","Provider did not report usage");
  if (m.rate > 0) metric(m.rate.toLocaleString(undefined,{maximumFractionDigits:1})+" tok/s","Provider generation speed for this response");
  else if (m.elapsedMs > 0 && t.complete && t.mode === "chat") {
    const counted = m.tokens != null;
    const rate = (counted ? m.tokens : Array.from(t.output || "").length)*1000/m.elapsedMs;
    metric(rate.toLocaleString(undefined,{maximumFractionDigits:1})+(counted ? " tok/s" : " chars/s"),"Average output over elapsed request time, including waiting");
  }
  return info;
}
function readMetrics(data, t) {
  conversation.measure(data,t.metrics);
  const tokens = data.usage?.completion_tokens ?? data.timings?.predicted_n;
  const rate = data.timings?.predicted_per_second;
  if (Number.isInteger(tokens) && tokens >= 0) t.metrics.tokens = tokens;
  if (Number.isFinite(rate) && rate > 0) t.metrics.rate = rate;
  else if (data.timings?.predicted_ms > 0 && data.timings?.predicted_n > 0)
    t.metrics.rate = data.timings.predicted_n*1000/data.timings.predicted_ms;
  else if (data.metrics?.generation_time_ms > 0 && t.metrics.tokens > 1)
    t.metrics.rate = (t.metrics.tokens-1)*1000/data.metrics.generation_time_ms;
  else if (data.metrics?.mean_itl_ms > 0) t.metrics.rate = 1000/data.metrics.mean_itl_ms;
}
function turnResult(t) {
  const result = node("div",null,"result"), live = memory.get(t.id);
  if (t.mode === "chat") {
    const reply = node("p",null,"reply"); reply.append(document.createTextNode(t.output || "")); result.append(reply);
    if (t.error || !t.output) result.append(node("p",t.error || pendingLabel(t),"turn-status"));
    return result;
  }
  if (t.error) { if (t.output) result.append(node("p",t.output)); result.append(node("p",t.error)); }
  else if (t.mode === "systemone" && t.output) {
    for (const [name,answer] of Object.entries(t.output)) {
      const row = node("div",null,"answer"), question = t.settings.questions.find(q => q.name === name);
      const probability = answer?.noul ?? (typeof answer === "number" && question?.type === "noul" ? answer : null);
      const value = probability != null ? percent(probability) : answer?.choice ?? answer?.score?.toLocaleString(undefined,{maximumFractionDigits:2}) ??
        (typeof answer === "object" ? JSON.stringify(answer) : String(answer));
      row.append(node("span",question?.instructions || name),node("strong",value));
      result.append(row);
      if (typeof probability === "number") result.append(meter(probability,question?.instructions || name));
      if (answer?.probabilities) {
        const detail = node("details"); detail.append(node("summary","Distribution"));
        for (const [option,p] of Object.entries(answer.probabilities)) {
          const label = answer.legend?.[option] ?? option;
          detail.append(node("span",label+" · "+percent(p)),meter(p,label));
        }
        result.append(detail);
      }
    }
  } else if (t.mode === "embeddings" && t.output) {
    for (const vector of t.output) {
      const details = node("details"); details.append(node("summary",vector.length+" dimensions"),node("p",JSON.stringify(vector))); result.append(details);
    }
  } else if (live?.urls) {
    const gallery = node("div",null,"gallery");
    for (const [i,url] of live.urls.entries()) {
      const item = node("div"), media = node(t.mode === "images" ? "img" : "audio"); media.src = url;
      if (t.mode === "images") media.alt = t.prompt + " · " + (i+1); else { media.controls = true; media.preload = "metadata"; }
      const link = node("a"); link.href = url; link.download = "mango-" + (i+1) + "." + live.ext; link.title = "Download output";
      link.setAttribute("aria-label",link.title); link.append(glyph("download")); item.append(media,link); gallery.append(item);
    }
    result.append(gallery);
  } else if (typeof t.output === "string" && t.output) result.append(node("p",t.output));
  else if (t.complete && mediaMode(t.mode)) result.append(node("p","Output expired"));
  else result.append(node("p",pendingLabel(t)));
  return result;
}
function pendingLabel(t) {
  return inFlight?.turn.id === t.id ? "Generating…" : "Interrupted · input saved.";
}
function updateResult(t, finished = false) {
  const result = document.getElementById("turn-" + t.id)?.querySelector(".result");
  if (!result) return false;
  const follow = nearBottom();
  if (t.mode === "chat") {
    const text = result.querySelector(".reply").firstChild;
    if (t.output && t.output.length > text.length) text.appendData(t.output.slice(text.length));
    const status = result.querySelector(".turn-status");
    if (t.error && !status) result.append(node("p",t.error,"turn-status"));
    else if (t.error) status.textContent = t.error;
    else if (t.output) status?.remove();
  } else result.replaceWith(turnResult(t));
  if (finished) {
    const footer = document.getElementById("turn-"+t.id).querySelector(".response-foot");
    footer.querySelector(".response-info").replaceWith(responseInfo(t));
    const copy = footer.querySelector('[aria-label="Copy response"]');
    if (copy) copy.hidden = !t.output;
    for(const el of footer.querySelectorAll('[aria-label="Edit reply"],[aria-label="Fork conversation"]')) el.hidden=!t.complete;
    drawActivity(t);
  }
  if (follow) bottom();
  return follow;
}
const dataUrl = blob => new Promise((resolve,reject) => {
  const reader = new FileReader(); reader.onload = () => resolve(reader.result);
  reader.onerror = () => reject(reader.error); reader.readAsDataURL(blob);
});
function isText(f) { return f.type.startsWith("text/") || /\.(txt|md|csv|tsv|jsonl?|toml|xml|ya?ml|log|js|ts|py|cs|html|css|c|cpp|rs|sh|ps1)$/i.test(f.name); }
async function chatContent(t,signal) {
  if(t.uploads?.length) return [t.prompt,"Attached in workspace: "+t.uploads.join(", ")].join("\n");
  if (!t.files.length) return t.prompt;
  const parts = t.prompt ? [{type:"text", text:t.prompt}] : [];
  for (const f of t.files) {
    if (/\.(docx|pdf)$/i.test(f.name)) {
      const {extract}=await import("./formats.mjs");
      parts.push({type:"text",text:f.name+"\n"+await extract(f,signal)}); continue;
    }
    if (isText(f)) { parts.push({type:"text",text:f.name+"\n"+await f.text()}); continue; }
    const url = await dataUrl(f);
    if (f.type.startsWith("image/")) parts.push({type:"image_url",image_url:{url}});
    else if (f.type.startsWith("video/")) parts.push({type:"video_url",video_url:{url}});
    else if (f.type.startsWith("audio/")) parts.push({type:"input_audio",input_audio:{data:url.split(",")[1],format:f.name.split(".").pop().toLowerCase()}});
    else parts.push({type:"file",file:{filename:f.name,file_data:url}});
  }
  return parts;
}
async function bodyFor(t, history,signal) {
  const s = Object.fromEntries(Object.entries(t.settings).filter(([,v]) => v !== "" && v != null));
  const body = {model:t.model};
  if (t.mode === "chat") {
    const messages = [];
    for (const previous of [...history.filter(turn => turn.complete && turn.output),t]) {
      const selected=previous===t;
      const content=!selected && previous.uploads?.length ? previous.prompt+"\n[Previous workspace inputs]" :
        !selected && previous.files.some(f=>!isText(f) || f.size>16384) ?
          previous.prompt+"\n[Earlier files: "+previous.files.map(f=>f.name).join(", ")+"]" : await chatContent(previous,signal);
      messages.push({role:"user",content});
      if (previous !== t) messages.push({role:"assistant",content:previous.output});
    }
    return {...body,...s,messages,stream:true,stream_options:{include_usage:true}};
  }
  if (t.mode === "images") return {...body,...s,prompt:t.prompt,response_format:"b64_json"};
  if (t.mode === "speech") return {...body,...s,input:t.prompt};
  if (t.mode === "transcription") {
    if (!t.files[0]) throw new Error("Attach an audio file.");
    const form = new FormData(); form.set("file",t.files[0]); form.set("model",t.model);
    if (s.language) form.set("language",s.language); return form;
  }
  const texts = [];
  for (const f of t.files.filter(isText)) texts.push(await f.text());
  if (t.mode === "embeddings") {
    if (texts.length !== t.files.length) throw new Error("Embeddings accept text files.");
    return {...body,input:[t.prompt,...texts].filter(Boolean)};
  }
  const questions = Object.create(null);
  for (const q of s.questions) {
    const name = q.name.trim();
    if (!name || Object.hasOwn(questions,name) || !q.instructions.trim()) throw new Error("Each question needs a unique name and instructions.");
    questions[name] = {type:q.type,instructions:q.instructions};
    if (q.type !== "noul") {
      if (q.criteria.length < 2 || q.criteria.some(item => !item.text.trim()))
        throw new Error("Enter at least two criteria.");
      if (q.type === "choice" && (q.criteria.some(item => !item.name.trim()) ||
          new Set(q.criteria.map(item => item.name.trim())).size !== q.criteria.length))
        throw new Error("Give each choice a unique ID.");
      questions[name].criteria = q.type === "score" ? q.criteria.map(item => item.text) :
        Object.fromEntries(q.criteria.map(item => [item.name.trim(),item.text]));
    }
  }
  const media = [];
  for (const f of t.files.filter(f => !isText(f))) {
    if (!/^(image|audio)\//.test(f.type)) throw new Error("Decisions accept text, image and audio files.");
    media.push(await dataUrl(f));
  }
  return {...body,state:[t.prompt,...texts].filter(Boolean).join("\n"),questions,...(media.length ? {files:media} : {})};
}
async function apiFetch(path, options = {}, credential = key) {
  const response = await fetch("/v1/"+path,{...options,headers:{Authorization:"Bearer "+credential,...options.headers},
    credentials:"omit",redirect:"error",cache:"no-store"});
  if (!response.ok) {
    if (website && response.status === 401 && key && credential === key) signOut();
    const data = await response.json().catch(() => ({}));
    throw Object.assign(new Error(data.error?.message || "Mango returned HTTP "+response.status), {status:response.status});
  }
  return response;
}
async function streamChat(response, t, agent=false) {
  const parsed=conversation.messageReader();
  if (!response.headers.get("content-type")?.includes("text/event-stream")) {
    const json = await response.json(); readMetrics(json,t);
    if(agent) { parsed.push(json.choices?.[0]?.message);return parsed.result(); }
    t.output = json.choices?.[0]?.message?.content;
    if (!t.output) throw new Error("The model returned no message."); return;
  }
  const reader = response.body.getReader(), decoder = new TextDecoder();
  let pending = "", finished = false, lastPaint = 0;
  t.output = "";
  function line(value) {
    if (!value.startsWith("data:")) return;
    const data = value.slice(5).trim(); if (data === "[DONE]") { finished = true; return; }
    if (!data) return;
    const json = JSON.parse(data); if (json.error) throw new Error(json.error.message || "Generation failed.");
    readMetrics(json,t);
    const choice = json.choices?.[0];
    if(agent) parsed.push(choice?.delta ?? choice?.message);
    else if (typeof choice?.delta?.content === "string") t.output += choice.delta.content;
  }
  try {
    while (!finished) {
      const chunk = await reader.read(); pending += decoder.decode(chunk.value,{stream:!chunk.done});
      const lines = pending.split("\n"); pending = lines.pop();
      for (const value of lines) line(value);
      if (chunk.done) { line(pending); break; }
      if (!agent && current.id === t.session && Date.now()-lastPaint > 100) {
        updateResult(t); lastPaint = Date.now();
      }
    }
  } finally {
    // Let the HTTPS proxy finish the response after [DONE] instead of resetting a successful stream.
    if (website && finished) {
      const timeout = setTimeout(() => reader.cancel().catch(() => {}), 1000);
      try { await reader.closed; } catch {} finally { clearTimeout(timeout); }
    } else await reader.cancel().catch(() => {});
  }
  if (agent && finished) return parsed.result();
  if (!finished || !t.output) throw new Error(finished ? "The model returned no message." : "The stream ended early.");
}
function imageBlob(item) {
  if (!item.b64_json) throw new Error("Expected inline image data.");
  const bytes = Uint8Array.fromBase64 ? Uint8Array.fromBase64(item.b64_json) : Uint8Array.from(atob(item.b64_json),c => c.charCodeAt(0));
  const type = bytes[0] === 255 ? "image/jpeg" : bytes[0] === 82 ? "image/webp" : "image/png";
  return new Blob([bytes],{type});
}
async function receive(response,t) {
  if (t.mode === "chat") return streamChat(response,t);
  if (t.mode === "speech") {
    const blob = await response.blob();
    if (!blob.size || !blob.type.startsWith("audio/") && blob.type !== "application/octet-stream") throw new Error("Expected an audio result.");
    memory.set(t.id,{urls:[URL.createObjectURL(blob)],ext:t.settings.response_format}); return;
  }
  const data = await response.json();
  readMetrics(data,t);
  if (t.mode === "images") {
    if (!data.data?.length) throw new Error("The model returned no images.");
    const blobs = data.data.map(imageBlob);
    memory.set(t.id,{urls:blobs.map(b => URL.createObjectURL(b)),ext:blobs[0].type.split("/")[1]}); return;
  }
  t.output = t.mode === "systemone" ? data.answers : t.mode === "embeddings" ? data.data?.map(row => row.embedding) : data.text;
  if (t.output == null) throw new Error("The response is missing its result.");
}
function requestJSON(body) {
  const content=JSON.stringify(body);
  if(key.startsWith("mango_") && content.includes(key)) throw Error("Remove the API key from the message or attached content.");
  if(new TextEncoder().encode(content).length>64*1024**2) throw Error("Request exceeds 64 MiB. Reduce attachments or start a new chat.");
  return content;
}
function agentContext(t,signal,options,catalog,enabled,context,history) {
  const selected=catalog.find(m=>m.id===t.model), auth=key, allowed=scopes;
  let adjusted=context;
  async function post(mode,body) {
    const content=requestJSON(body);
    for(let attempt=0;;attempt++) {
      signal.throwIfAborted();
      try {
        return await apiFetch(endpoints[mode],{method:"POST",headers:{"Content-Type":"application/json"},
          body:content,signal:AbortSignal.any([signal,AbortSignal.timeout(600000)])},auth);
      } catch(error) {
        // A 429 explicitly refused admission. A broken connection could have completed a generation.
        if(error.status!==429 || attempt>=Math.min(options.retries,2)) throw error;
        const wait=attempt?60000:2000;
        const status=document.getElementById("turn-"+t.id)?.querySelector(".activity-log>summary span");
        if(status) status.textContent="Request limit · retrying in "+(wait/1000)+"s";
        await new Promise((resolve,reject)=>{
          const timer=setTimeout(()=>{ signal.removeEventListener("abort",stop);resolve(); },wait);
          function stop() {clearTimeout(timer);reject(signal.reason);}
          signal.addEventListener("abort",stop,{once:true});
        });
      }
    }
  }
  return {t,enabled,context,models:catalog,preferences:options,signal,db:database,confirm:replaceSpaces,
    usedBefore:history.some(row=>row.generation),
    canSee:type=>(!allowed || allowed.has(type+"input")) && (selected.input_modalities?.includes(type) ||
      type==="image" && selected.capabilities.includes("vision")),
    input:file=>chatContent({files:[file],prompt:"Requested file "+file.name},signal),
    attach:file=>attachResult(t,file,signal),
    checkpoint:()=> {
      if(t.files.length) return;
      return write((ss,ts,tx)=>{
        const req=ss.get(t.session);
        req.onsuccess=()=>{ if(req.result) ts.put(t);else tx.abort(); };
      });
    },
    trace:event=>{
      if(event!==t.actions.at(-1)) t.actions.push(event);
      if(current.id===t.session) { const follow=nearBottom();drawActivity(t);if(follow)bottom(); }
    },
    async complete(base,system,past,user,active,media,tighter) {
      const inputType=media?.some(part=>part.type==="image_url")?"image":media?"audio":"text";
      const capacity=Math.min(adjusted,selected.context_size_by_input?.[inputType] || context);
      const messages=conversation.fit({system,past,user,active,media,tools:base.tools,context:capacity,tighter});
      const response=await post("chat",{...base,messages});
      const request={metrics:{}};
      try {return await streamChat(response,request,true);}
      finally {
        conversation.accumulate(t.metrics,request.metrics);
        if(request.metrics.input>capacity*.80) adjusted=Math.floor(capacity*.82);
      }
    },
    async generate(name,model,args) {
      const image=name==="image", mode=image?"images":"speech";
      const response=await post(mode,image?{model,prompt:args.prompt,n:1,response_format:"b64_json"}:
        {model,input:args.text,response_format:"wav"});
      const max=image?32*1024**2:22*1024**2;
      const reader=response.body.getReader(), chunks=[];
      let size=0;
      while(true) {
        const {value,done}=await reader.read();
        if(done) break;
        if((size+=value.byteLength)>max) {await reader.cancel();throw Error("Media too large. Request a smaller output.");}
        chunks.push(value);
      }
      if(!size) throw Error("Media result was empty.");
      if(!image) {
        const type=response.headers.get("content-type")?.split(";")[0];
        if(type!=="application/octet-stream" && !type?.startsWith("audio/")) throw Error("Expected audio.");
        return {blob:new Blob(chunks,{type:type.startsWith("audio/")?type:"audio/wav"}),ext:type==="audio/mpeg"?"mp3":"wav"};
      }
      const data=JSON.parse(await new Blob(chunks).text());
      if(data.usage) {const usage={};conversation.measure(data,usage);conversation.accumulate(t.metrics,usage);}
      const blob=imageBlob(data.data?.[0] || {});
      return {blob,ext:blob.type.split("/")[1]};
    }
  };
}
async function submit(event) {
  event.preventDefault();
  if (!key) return openKey();
  if (inFlight) return;
  const prompt = $("#prompt").value.trim();
  if (!prompt && !files.length) { notice("Enter an input or attach a file."); return; }
  const isNew = !current.at;
  const s = {...current,at:Date.now(),settings:structuredClone(current.settings)};
  if (!current.at) s.title = (prompt || files[0].name).split("\n")[0].slice(0,72);
  if (s.mode === "chat" && !$("#effort").value) delete s.settings.reasoning_effort;
  const t = {id:uid(),session:s.id,at:s.at,mode:s.mode,model:s.model,prompt,files:[...files],settings:s.settings};
  const controller = new AbortController();
  const history=turns.slice(), catalog=models, options=preferences;
  const enabled=Object.fromEntries(toolChoices().filter(k=>options[k]).map(k=>[k,true]));
  const selected=catalog.find(m=>m.id===t.model);
  const context=selected?.context_size_by_input?.text || selected?.context_size || (Object.keys(enabled).length?8192:65536);
  inFlight = {turn:t,controller}; modelControls(); notice();
  let saved = false, started;
  try {
    let agent,ctx;
    if(Object.keys(enabled).length) {
      agent=await import("./agent.mjs");
      ctx=agentContext(t,controller.signal,options,catalog,enabled,context,history);
      if(!await agent.prepare(ctx)) return;
    }
    if(t.mode==="chat" && t.files.reduce((n,f)=>n+f.size,0)>64*1024**2) throw Error("Attachments exceed 64 MiB.");
    const body = await bodyFor(t,history,controller.signal);
    if(!agent && t.mode==="chat") body.messages=conversation.fit({past:body.messages.slice(0,-1),user:body.messages.at(-1),context});
    controller.signal.throwIfAborted();
    await write((ss,ts,tx) => {
      function save() { ss.put(s); ts.add(t); }
      if (isNew) save(); else { const req = ss.get(s.id); req.onsuccess = () => req.result ? save() : tx.abort(); }
    });
    saved = true; sessions = [s,...sessions.filter(item => item.id !== s.id)];
    if (current.id === s.id) {
      current = {...s,model:current.model,settings:structuredClone(current.settings)};
      files = []; $("#prompt").value = ""; renderOptions(); drawFiles();
      if (!turns.some(row => row.id === t.id)) { turns.push(t); $("#turns").append(turnArticle(t)); }
      $("#options").hidden = true; $("#adjust").setAttribute("aria-expanded","false");
      rail(); bottom();
    }
    const multipart = body instanceof FormData;
    t.metrics = {}; started = performance.now();
    if(agent) t.output=await agent.run(ctx,body);
    else {
      const response = await apiFetch(endpoints[t.mode], {method:"POST",headers:multipart ? {} : {"Content-Type":"application/json"},
        body:multipart ? body : requestJSON(body),signal:controller.signal});
      await receive(response,t);
    }
    t.complete = true;
  } catch (error) {
    t.error = controller.signal.aborted ? "Generation stopped." : error.message;
    if (current.id === s.id) notice(t.error);
  } finally {
    if (started !== undefined) t.metrics.elapsedMs = Math.round(performance.now()-started);
    if (saved) {
      try { await write((ss,ts) => { const read = ss.get(s.id); read.onsuccess = () => { if (read.result) ts.put(t); }; }); }
      catch (error) { storageError(error); }
    }
    inFlight = null; modelControls();
    if (saved && current.id === s.id) {
      const follow = updateResult(t,true);
      if (follow && t.complete && t.mode === "images") {
        const gallery = document.getElementById("turn-" + t.id)?.querySelector(".gallery");
        const top = $("#scroll").scrollTop;
        if (gallery) {
          await Promise.allSettled([...gallery.querySelectorAll("img")].map(img => img.decode()));
          if (gallery.isConnected && $("#scroll").scrollTop === top) bottom();
        }
      }
    }
  }
}
async function refresh() {
  const epoch = ++catalogEpoch;
  if (!key) { models = []; modelControls(); return; }
  try {
    const response=await apiFetch("models"), data=await response.json();
    if (epoch !== catalogEpoch) return;
    if(response.headers.has("Mango-Scopes")) scopes=new Set(response.headers.get("Mango-Scopes").split(","));
    models = data.data; modelControls();
  } catch (error) { if (epoch === catalogEpoch) { models = []; modelControls(); notice(error.message); } }
}
function networkSample(data) {
  if (Number.isFinite(data.waiting)) return {kind:"queue",value:data.waiting,label:data.waiting+" queued"};
  // Earlier nodes expose observed serving slots without a queue depth.
  const nodes = data.nodes?.filter(n => Number.isFinite(n.servingSlots) && Number.isFinite(n.availableSlots));
  if (!nodes?.length) return null;
  const total = nodes.reduce((sum,n) => sum+n.servingSlots,0);
  const available = nodes.reduce((sum,n) => sum+n.availableSlots,0);
  return {kind:"slots",value:available,label:available+" of "+total+" serving slots available"};
}
async function poll() {
  if (polling || !key || document.hidden || !onScreen) return;
  polling = true; const credential = key;
  try {
    await refresh();
    if (website) return;
    const data = await (await apiFetch("network/capacity",{},credential)).json();
    if (credential !== key) return;
    const measured = data.generationTokensPerSecond;
    const rate = measured ?? (data.outputTokensLast10Minutes == null ? null : data.outputTokensLast10Minutes/data.windowSeconds);
    const sample = networkSample(data), pulse = $("#pulse");
    pulse.hidden = !sample;
    if (!sample) return;
    if (pulse.dataset.metric !== sample.kind) samples = [];
    pulse.dataset.metric = sample.kind;
    samples = [...samples.slice(-15),sample.value];
    const peak = Math.max(1,...samples);
    const history = samples.length === 1 ? [sample.value,sample.value] : samples;
    $("#pulse polyline").setAttribute("points",history.map((n,i) => (i*42/(history.length-1))+","+(17-n*14/peak)).join(" "));
    pulse.title = "Network · "+sample.label+(Number.isFinite(rate) ? " · "+rate.toFixed(1)+" tok/s "+(measured == null ? "over the last 10 minutes" : "on the latest generation") : "")+(data.missing?.length ? " · partial coverage" : "");
    pulse.setAttribute("aria-label",pulse.title);
  } catch { if (credential === key) $("#pulse").hidden = true; }
  finally { polling = false; }
}
function editSessionDialog(session, rename) {
  const dialog = $("#session-dialog"), input = $("#session-name");
  $("#session-action-title").textContent = rename ? "Rename thread" : "Delete “"+session.title+"”?";
  $("#session-apply").textContent = rename ? "Rename" : "Delete";
  $("#session-name-label").hidden = input.disabled = !rename;
  input.value = session.title; dialog.returnValue = "";
  const closed = new Promise(resolve => dialog.addEventListener("close",() =>
    resolve(dialog.returnValue === "apply" ? (rename ? input.value.trim() : true) : null),{once:true}));
  dialog.showModal();
  if (rename) { input.focus(); input.select(); }
  return closed;
}
function signOut() {
  document.documentElement.setAttribute("data-locked","");
  inFlight?.controller.abort();
  if (localStorage.getItem(storageKey) === key) localStorage.removeItem(storageKey);
  location.reload();
}
function unlockWebsite() {
  const form = $("#access form"), input = $("#access-key"), message = $("#access-message");
  const submit = form.querySelector("button");
  return new Promise(resolve => {
    async function verify(value, remember) {
      if (submit.disabled) return;
      submit.disabled = input.disabled = true;
      message.textContent = "Checking key…";
      try {
        const response = await apiFetch("models",{},value);
        const allowed = new Set((response.headers.get("Mango-Scopes") || "").split(","));
        if (!Object.keys(modes).some(mode => allowed.has(mode))) throw new Error("This key has no Webchat operations.");
        const catalog = await response.json();
        // Separate libraries on shared browsers without putting a credential in a database name.
        const hash = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(value));
        libraryName += "." + Array.from(new Uint8Array(hash), n => n.toString(16).padStart(2,"0")).join("");
        if (remember) localStorage.setItem(storageKey,value);
        else localStorage.removeItem(storageKey);
        key = value; scopes = allowed; models = catalog.data;
        input.value = "";
        document.documentElement.removeAttribute("data-locked");
        resolve();
      } catch (error) {
        if (error.status === 401 && localStorage.getItem(storageKey) === value) localStorage.removeItem(storageKey);
        message.textContent = error.message;
        submit.disabled = input.disabled = false;
        input.focus();
      }
    }
    form.onsubmit = event => { event.preventDefault(); verify(input.value.trim(), $("#remember").checked); };
    const saved = localStorage.getItem(storageKey);
    if (saved) verify(saved,true); else input.focus();
  });
}
function openKey() { $("#credential").value = key; $("#key-dialog").showModal(); $("#credential").focus(); }
let onScreen = true;
async function boot() {
  if (website) {
    window.addEventListener("pageshow", event => { if (event.persisted) location.reload(); });
    window.addEventListener("storage", event => {
      if (event.key === storageKey || event.key === null) location.reload();
    });
    await unlockWebsite();
  }
  document.body.classList.toggle("embedded",window.self !== window.top);
  initThreadChoices();
  current = firstDraft();
  setupPreferences();
  const cancel = button("Stop generation","close",() => inFlight?.controller.abort()); cancel.id = "cancel"; cancel.hidden = true;
  $("#send").before(cancel);
  $("#attach").replaceChildren(glyph("add")); $("#adjust").replaceChildren(glyph("system"));
  $("#api-key").onclick = openKey; $("#dismiss").onclick = () => $("#key-dialog").close();
  if (website) {
    $("#api-key").replaceChildren(glyph("key"), "Sign out");
    $("#api-key").onclick = signOut;
  }
  $("#key-dialog form").onsubmit = async event => {
    event.preventDefault();
    try {
      const next = $("#credential").value.trim();
      if(next!==key) inFlight?.controller.abort();
      if (next) localStorage.setItem("mango.webchat.key",next); else localStorage.removeItem("mango.webchat.key");
      key = next; catalogEpoch++; models = []; samples = []; $("#pulse").hidden = true; $("#pulse polyline").setAttribute("points","");
      $("#credential").value = ""; $("#key-dialog").close(); notice(); await refresh(); await poll();
    } catch (error) { storageError(error); }
  };
  $("#attach").onclick = () => $("#upload").click();
  $("#upload").onchange = e => { files = current.mode === "transcription" ? [...e.target.files] : [...files,...e.target.files]; e.target.value = ""; drawFiles(); };
  $("#new").onclick = newThread;
  $("#dismiss-new").onclick = () => $("#new-dialog").close();
  $("#dismiss-actions").onclick = () => $("#thread-actions").close();
  $("#rename").onclick = async () => {
    $("#thread-actions").close();
    const s = actionThread, title = await editSessionDialog(s,true);
    if (!title || title === s.title) return;
    try {
      await write((ss,ts,tx) => {
        const req = ss.get(s.id);
        req.onsuccess = () => { if (req.result) ss.put({...req.result,title}); else tx.abort(); };
      });
      s.title = title; const stored = sessions.find(row => row.id === s.id); if (stored) stored.title = title;
      if (current.id === s.id) current.title = title;
      rail();
    } catch (error) { storageError(error); }
  };
  $("#remove").onclick = async () => {
    $("#thread-actions").close();
    const s = actionThread;
    if (!s.at || inFlight || !await editSessionDialog(s,false)) return;
    try {
      const rows = await readRows("turns",s.id);
      await write((ss,ts,tx) => {
        tx.objectStore("spaces").delete(s.id);
        ss.delete(s.id); const req = ts.index("session").openCursor(s.id);
        req.onsuccess = () => { const cursor = req.result; if (cursor) { cursor.delete(); cursor.continue(); } };
      });
      for (const t of rows) { memory.get(t.id)?.urls.forEach(url => URL.revokeObjectURL(url)); memory.delete(t.id); }
      sessions = sessions.filter(item => item.id !== s.id);
      if (current.id === s.id) {
        await choose(sessions[0] || firstDraft());
        if (!sessions.length) newThread();
      } else rail();
    } catch (error) { storageError(error); }
  };
  if (!website) window.addEventListener("storage", event => {
    if (event.key === "mango.webchat.key" || event.key === null) {
      inFlight?.controller.abort();
      key = localStorage.getItem("mango.webchat.key") || ""; models = []; samples = [];
      $("#pulse").hidden = true; $("#pulse polyline").setAttribute("points",""); refresh();
    }
  });
  $("#model").onchange = () => { current.model = $("#model").value; delete current.settings.reasoning_effort; modelControls(); };
  $("#effort").onchange = () => { current.settings.reasoning_effort = $("#effort").value; modelControls(); };
  $("#adjust").onclick = () => { $("#options").hidden = !$("#options").hidden; $("#adjust").setAttribute("aria-expanded",String(!$("#options").hidden)); };
  $("#menu").onclick = () => setLibrary(true);
  $("#scrim").onclick = $("#close-library").onclick = () => setLibrary(false);
  matchMedia("(max-width:780px)").addEventListener("change",() => setLibrary(false));
  $("#latest").onclick = () => { bottom(); $("#scroll").focus({preventScroll:true}); };
  $("#scroll").onkeydown = event => {
    if (event.target !== event.currentTarget || event.shiftKey || event.altKey || event.metaKey || event.ctrlKey) return;
    const scroll = event.currentTarget, page = Math.max(1,scroll.clientHeight - 32);
    switch (event.key) {
      case "Home": scroll.scrollTop = 0; break;
      case "End": bottom(); break;
      case "PageUp": scroll.scrollTop -= page; break;
      case "PageDown": scroll.scrollTop += page; break;
      default: return;
    }
    event.preventDefault();
  };
  const transcript = $("#scroll");
  let atEnd = true;
  const showLatest = () => { atEnd = nearBottom(); $("#latest").hidden = atEnd; };
  transcript.addEventListener("scroll",showLatest,{passive:true});
  const size = new ResizeObserver(entries => {
    if (atEnd && entries.some(entry => entry.target === transcript)) bottom();
    showLatest();
  });
  size.observe(transcript); size.observe($(".sheet"));
  document.addEventListener("keydown",e => {
    if (e.key === "Escape" && !$("dialog[open]") && $("#library").classList.contains("open")) setLibrary(false);
  });
  $(".composer").addEventListener("invalid", e => {
    if ($("#options").contains(e.target)) { $("#options").hidden = false; $("#adjust").setAttribute("aria-expanded","true"); }
  },true);
  $(".composer").onsubmit = submit;
  $("#prompt").onkeydown = e => { if (e.key === "Enter" && !e.shiftKey && !e.isComposing) { e.preventDefault(); if (!$("#send").disabled) $(".composer").requestSubmit(); } };
  try {
    if (!website) key = localStorage.getItem(storageKey) || "";
    database = await openDb(); sessions = await readRows("sessions");
    await choose(sessions.sort((a,b) => b.at-a.at)[0] || current);
    if (!sessions.length) newThread();
  } catch (error) { await choose(current); storageError(error); }
  new IntersectionObserver(entries => { onScreen = entries[0].isIntersecting; if (onScreen) poll(); }).observe(document.body);
  document.addEventListener("visibilitychange",() => { if (!document.hidden) poll(); }); setInterval(poll,30000);
}
if (typeof module !== "undefined" && module.exports) module.exports = {bodyFor, defaults, networkSample};
else boot();
