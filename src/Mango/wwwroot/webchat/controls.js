"use strict";
const prefKey = "mango.webchat.preferences";
const toolLabels={workspace:["folder","Workspace"],images:["image","Images"],speech:["speaker","Speech"]};
function loadPreferences() {
  try { return conversation.settings(JSON.parse(localStorage.getItem(prefKey))); }
  catch { return conversation.settings(); }
}
let preferences=loadPreferences();
const toolChoices = () => conversation.available(current.mode,current.model,models,scopes);
function savePreferences(values) {
  preferences=conversation.settings(values);
  try { localStorage.setItem(prefKey,JSON.stringify(preferences)); }
  catch(e) { storageError(e); }
  toolControls();
}
function switches(container,values,instant) {
  container.replaceChildren(...toolChoices().map(name=>{
    const [icon,label]=toolLabels[name], row=node("label",null,"setting"), input=node("input");
    input.name=name;input.type="checkbox";input.checked=values[name];input.setAttribute("role","switch");
    row.title=({workspace:"Agent tools for files, reports and ZIPs",images:"Generate images in chat",speech:"Generate spoken audio in chat"})[name];
    if(instant) input.onchange=()=>savePreferences({...preferences,[name]:input.checked});
    row.append(glyph(icon),node("span",label),input);
    return row;
  }));
}
function toolControls() {
  const names=toolChoices(), n=names.filter(k=>preferences[k]).length, menu=$("#tool-menu");
  menu.hidden=names.length===0;
  menu.classList.toggle("enabled",n>0);
  menu.replaceChildren(glyph("tool"));
  if(n) menu.append(node("small",String(n)));
  menu.title=n?"Tools · "+names.filter(k=>preferences[k]).map(k=>toolLabels[k][1]).join(", "):"Tools";
  const pop=$("#tool-choices");
  if(menu.hidden && pop.matches(":popover-open")) pop.hidePopover();
  if(!pop.matches(":popover-open")) switches(pop,preferences,true);
}
function setupPreferences() {
  const pop=$("#tool-choices"), dlg=$("#settings-dialog"), form=dlg.querySelector("form");
  pop.addEventListener("beforetoggle",e=>{
    if(e.newState==="open") {
      switches(pop,preferences,true);
      const rect=$("#tool-menu").getBoundingClientRect();
      pop.style.left=Math.max(8,Math.min(innerWidth-220,rect.left-6))+"px";
      pop.style.bottom=Math.max(8,innerHeight-rect.top+5)+"px";
    }
  });
  function fill(values) {
    switches($("#settings-tools"),values,false);
    form.elements.single.checked=values.single;
    for(const [k,[min,max]] of Object.entries(conversation.limits)) Object.assign(form.elements[k],{min,max,value:values[k]});
  }
  $("#preferences").onclick=()=>{fill(preferences);dlg.showModal();};
  $("#settings-close").onclick=()=>dlg.close();
  $("#restore-settings").onclick=()=>fill(conversation.defaults);
  form.onsubmit=e=>{
    e.preventDefault();
    const next={...preferences};
    for(const el of form.querySelectorAll("input")) next[el.name]=el.type==="checkbox"?el.checked:el.valueAsNumber;
    savePreferences(next);dlg.close();
  };
  window.addEventListener("storage",e=>{
    if(e.key===prefKey) {preferences=loadPreferences();toolControls();}
  });
}
const fileSize=n=>n>=1048576?(n/1048576).toFixed(1)+" MB":Math.max(1,Math.ceil(n/1024))+" KB";
function ask(dlg) {
  dlg.returnValue="";
  const result=new Promise(resolve=>dlg.addEventListener("close",()=>resolve(dlg.returnValue==="apply"),{once:true}));
  dlg.showModal();
  return result;
}
async function replaceSpaces(rows) {
  const {archive,bytes}=await import("./workspace.mjs");
  $("#replace-list").replaceChildren(...rows.map(r=>{
    const div=node("div",null,"setting");
    const title=sessions.find(s=>s.id===r.session)?.title || "Previous workspace";
    div.append(node("span",title+" · "+r.files.filter(f=>f.blob).length+" files · "+fileSize(bytes(r.files))));
    if(r.files.length) div.append(button("Download workspace ZIP","download",async()=>{
      try {
        const link=node("a"); link.href=URL.createObjectURL(await archive(r.files));link.download="workspace.zip";link.click();
        setTimeout(()=>URL.revokeObjectURL(link.href),30000);
      } catch(e) { div.append(node("span",e.message)); }
    }));
    return div;
  }));
  return ask($("#replace-dialog"));
}

const events={models:["model","Listed models"],image:["image","Generated image"],speech:["speaker","Generated audio"],
  read:["eye","Read"],upload:["download","Attached"],workspace:["folder","Workspace"],document:["paper","Document"],
  correction:["warning","Correction"],user_message:["chat","Sent reply"]};
function eventLabel(ev) {
  const [icon,label]=Object.hasOwn(events,ev.name)?events[ev.name]:["tool","Tool"];
  let args={};
  try { args=JSON.parse(ev.call.arguments) || {}; } catch {}
  const verb=({write:"Writing",append:"Appending",move:"Moving",mkdir:"Creating folder",zip:"Compressing",list:"Listing",remove:"Removing",
    fields:"Inspecting",fill:"Filling",create:"Composing"})[args.action];
  const status=({image:"Generating image",speech:"Generating audio",read:"Reading",upload:"Attaching",models:"Listing models",user_message:"Replying"})[ev.name];
  const text=ev.error?"Correction · "+(ev.call?.name || "Missing reply"):
    (ev.pending?verb || status || label:args.action?label+" · "+args.action:label)+(args.path?" "+args.path:"");
  return [ev.error?"warning":icon,text];
}
function drawActivity(t,root) {
  const details=root || document.getElementById("turn-"+t.id)?.querySelector(".activity-log");
  if(!details || !t.actions) return;
  const busy=inFlight?.turn===t, last=t.actions.at(-1), count=t.actions.length;
  const [icon,label]=last?eventLabel(last):["bolt","Thinking"];
  const top=details.firstElementChild;
  details.classList.toggle("running",busy);
  top.replaceChildren(glyph("chevron"),glyph(busy?icon:"tool"),
    node("span",busy?label:(count+" action"+(count===1?"":"s"))),
    node("small",busy && count?String(count):t.rounds?t.rounds+(t.rounds===1?" round":" rounds"):""));
  for(let i=Math.max(0,details.children.length-2);i<count;i++) {
    const ev=t.actions[i];
    let row=details.children[i+1];
    if(!row) {row=node("details");row.append(node("summary"),node("pre"));details.append(row);}
    const [ico,title]=eventLabel(ev);
    row.classList.toggle("failed",!!ev.error);
    row.firstElementChild.replaceChildren(glyph(ico),node("span",title),glyph("chevron"));
    let call=ev.call?.arguments, result=ev.result;
    try {call=JSON.stringify(JSON.parse(call),null,2);} catch {}
    try {result=JSON.stringify(JSON.parse(result),null,2);} catch {}
    row.lastElementChild.textContent=(ev.call?ev.call.name+" "+call+"\n\n":"")+(result || (ev.pending?"Working…":"Interrupted"));
  }
}
const previewUrls=new Map();
function releasePreviews() {
  for(const url of previewUrls.values()) URL.revokeObjectURL(url);
  previewUrls.clear();
}
async function workspaceFiles(id) {
  return new Promise((resolve,reject)=>{
    const req=database.transaction("spaces").objectStore("spaces").get(id);
    req.onsuccess=()=>resolve(req.result);req.onerror=()=>reject(req.error);
  });
}
function renderFiles(t,div) {
  div ||= document.getElementById("turn-"+t.id)?.querySelector(".deliveries");
  if(!div) return;
  div.replaceChildren(...(t.attachments||[]).map(file=>{
    const row=node("div",null,"delivery"), title=node("strong",file.name),info=node("small",fileSize(file.size));
    const heading=node("div",null,"file-heading"); heading.append(glyph("paper"),title,info);row.append(heading);
    async function preview() {
      let blob=memory.get(t.id)?.files?.get(file.id);
      if(!blob && file.saved) {
        const space=await workspaceFiles(t.session);
        if(space?.generation===t.generation) blob=space.files.find(f=>f.id===file.id)?.blob;
      }
      if(!blob) {info.textContent="Expired";return;}
      if(!row.isConnected) return;
      if(!previewUrls.has(file.id)) previewUrls.set(file.id,URL.createObjectURL(blob));
      const url=previewUrls.get(file.id),link=node("a");
      link.download=file.name; link.href=url; link.title="Download "+file.name;link.setAttribute("aria-label",link.title);
      link.append(glyph("download")); heading.append(link);
      if(/^image\/(png|jpeg|webp|gif)$/.test(blob.type)) {
        const img=node("img");img.src=url;img.alt=file.name;img.loading="lazy";row.prepend(img);
      } else if(blob.type.startsWith("audio/")) {
        const audio=node("audio");audio.controls=true;audio.preload="metadata";audio.src=url;row.prepend(audio);
      } else if(file.preview) row.prepend(node("div",file.preview,"file-preview"));
      else if(/^(text\/|application\/json)/.test(blob.type)) row.prepend(node("div",await blob.slice(0,280).text(),"file-preview"));
      else row.prepend(node("div",file.name.split(".").pop().toUpperCase(),"file-preview"));
    }
    queueMicrotask(()=>preview().catch(()=>{info.textContent="Unavailable";}));
    return row;
  }));
}
async function attachResult(t,entry,signal) {
  const {path,blob}=entry;
  if(entry.id && t.attachments.some(a=>a.id===entry.id)) return;
  let name=path.split("/").at(-1);
  if(/\.(exe|scr|bat|cmd|ps1|com|vbs|msi|jar|lnk|url|sh|js|mjs|hta|html?|svg)$/i.test(name)) name+=".txt";
  const file={id:entry.id || uid(),name,size:blob.size,saved:!!entry.id};
  if(!entry.id) {
    if(!memory.has(t.id)) memory.set(t.id,{files:new Map()});
    memory.get(t.id).files.set(file.id,blob);
  }
  if(/\.(docx|pdf)$/i.test(path)) {
    try {
      const {extract}=await import("./formats.mjs");
      file.preview=(await extract(new File([blob],file.name),signal)).replace(/\n+/g,"\n").trim().slice(0,240);
    } catch { file.preview="Document · "+file.name; }
  } else if(/\.zip$/i.test(path)) {
    try { file.preview=await (await import("./formats.mjs")).convert({action:"contents",blob},signal); } catch {}
  }
  signal.throwIfAborted();
  t.attachments.push(file);
  if(current.id===t.session) { const follow=nearBottom(); renderFiles(t); if(follow) bottom(); }
}
async function editMessage(t,user) {
  if(inFlight) return;
  $("#edit-title").textContent=user?"Edit and fork":"Edit reply";
  $("#edit-text").value=user?t.prompt:t.output;
  $("#edit-apply").textContent=user?"Send in new thread":"Save";
  if(!await ask($("#edit-dialog"))) return;
  const value=$("#edit-text").value.trim();
  if(!value) return;
  if(user) return forkThread(t,value);
  try {
    const updated={...t,output:value,editedAt:Date.now()};
    if(t.actions) updated.actions=t.actions.map(e=>e.name==="user_message" && !e.error?
      {...e,call:{name:"user_message",arguments:JSON.stringify({text:value})}}:e);
    await write((ss,ts,tx)=>{
      const req=ts.get(t.id);
      req.onsuccess=()=>{ if(req.result && req.result.editedAt===t.editedAt) ts.put(updated); else tx.abort(); };
    });
    Object.assign(t,updated);document.getElementById("turn-"+t.id)?.replaceWith(turnArticle(t));
  } catch(e) {storageError(e);}
}
async function forkThread(t,edited) {
  if(inFlight) return;
  const s={...current,id:uid(),title:("Fork · "+current.title).slice(0,72),at:Date.now()};
  const prefix=turns.slice(0,turns.indexOf(t)+(edited===undefined?1:0)).map(row=>({...row,id:uid(),session:s.id,
    attachments:row.attachments?.map(f=>({...f,saved:false,preview:undefined}))}));
  try {
    let reuse=[...t.files];
    if(edited && t.uploads?.length) {
      const space=await workspaceFiles(t.session);
      if(space?.generation===t.generation) for(const path of t.uploads) {
        const f=space.files.find(f=>f.path===path);
        if(f?.blob) reuse.push(new File([f.blob],path.split("/").at(-1),{type:f.blob.type}));
      }
      if(reuse.length<t.uploads.length) { notice("Original files expired. Attach them to a new message.");return; }
    }
    await write((ss,ts)=>{ss.add(s);for(const row of prefix) ts.add(row);});
    sessions.unshift(s);await choose(s);
    if(edited!==undefined) {files=reuse;drawFiles();$("#prompt").value=edited;$(".composer").requestSubmit();}
    else $("#prompt").focus();
  } catch(e) {storageError(e);}
}
