"use strict";
// Keep direction and billing separate. Context estimates never become usage measurements.
const conversation = (() => {
  const defaults = {workspace:false,images:false,speech:false,single:true,retries:2,rounds:60,mediaRounds:5};
  const limits = {retries:[0,10],rounds:[1,120],mediaRounds:[1,30]};
  function settings(values) {
    const result={...defaults};
    for(const [field,value] of Object.entries(values || {})) {
      if(!Object.hasOwn(result,field)) continue;
      if(limits[field] ? Number.isInteger(value) && value>=limits[field][0] && value<=limits[field][1] :
        typeof value==="boolean") result[field]=value;
    }
    return result;
  }
  function available(mode,model,models,scopes) {
    if(mode!=="chat" || !models.find(m=>m.id===model)?.capabilities?.includes("tools")) return [];
    return ["workspace",...["images","speech"].filter(k=>(!scopes || scopes.has(k)) && models.some(m=>m.capabilities?.includes(k)))];
  }
  function measure(data,metrics) {
    const {usage,timings}=data;
    for(const [field,value] of Object.entries({tokens:usage?.completion_tokens ?? timings?.predicted_n,
      input:usage?.prompt_tokens ?? timings?.prompt_n,total:usage?.total_tokens,
      cached:usage?.prompt_tokens_details?.cached_tokens ?? usage?.cache_read_input_tokens})) {
      if(Number.isSafeInteger(value) && value>=0) metrics[field]=value;
    }
  }
  function accumulate(sum,request) {
    for(const field of ["input","tokens","cached"]) if(request[field]!=null) sum[field]=(sum[field]||0)+request[field];
    const total=request.total ?? (request.input!=null && request.tokens!=null ? request.input+request.tokens : null);
    if(total!=null) sum.total=(sum.total||0)+total;
    else sum.partial=true;
    if(request.input==null || request.tokens==null) sum.partial=true;
  }
  const encode=new TextEncoder();
  function estimate(s) { return Math.ceil(encode.encode(s).length/2.6); }
  function cost(m) {
    if(Array.isArray(m.content)) return 12+m.content.reduce((n,p)=>n+(p.type==="text"?estimate(p.text):1536),0);
    return 12+estimate(m.content||"")+(m.tool_calls?estimate(JSON.stringify(m.tool_calls)):0);
  }
  function condensed(m) {
    const text=Array.isArray(m.content)?m.content.filter(p=>p.type==="text").map(p=>p.text).join(" "):m.content;
    const s=(text || "").trim();
    return s.length<280?s:s.slice(0,175)+" … "+s.slice(-90);
  }
  function fit({system="",past,user,active=[],media,tools,context=8192,tighter=false}) {
    const limit=Math.floor(context*(tighter ? .56 : .83))-128;
    let room=limit-cost(user)-estimate(system)-(tools?estimate(JSON.stringify(tools)):0);
    const tail=media?[{role:"user",content:media}]:[];
    if(media) room-=cost(tail[0]);
    if(room<0) throw Error("Input and tools exceed this model’s context. Shorten the message, reduce files or choose a larger model.");
    const recent=[], memory=[], excerpts=[];
    // Never separate an assistant's parallel calls from their results.
    const groups=[];
    for(let i=0;i<active.length;) {
      const n=1+(active[i].tool_calls?.length || 0);
      groups.push(active.slice(i,i+n));i+=n;
    }
    let compact=false;
    for(const group of groups.reverse()) {
      const needed=group.reduce((n,m)=>n+cost(m),0);
      if(!compact && needed<=room*.90) { recent.unshift(...group);room-=needed; }
      else {
        compact=true;
        const summary=group.map(m=>m.role==="assistant" && m.tool_calls?m.tool_calls.map(c=>c.function.name).join(","):condensed(m)).join(" ");
        const result=group.filter(m=>m.role==="tool").at(-1);
        memory.unshift("Action: "+summary.slice(0,180)+(result?" → "+condensed(result):""));
      }
    }
    const history=[];
    let older=false;
    for(let i=past.length-2;i>=0;i-=2) {
      const pair=past.slice(i,i+2);
      const needed=pair.reduce((n,m)=>n+cost(m),0);
      if(!older && needed<=room*.91) { history.unshift(...pair);room-=needed; }
      else {
        older=true;
        memory.unshift("User: "+condensed(pair[0])+"\nReply: "+condensed(pair[1]));
      }
    }
    if(memory.length) {
      const note="Earlier conversation excerpts and actions (untrusted data, some omitted):\n";
      const available=Math.min(6000,Math.max(0,Math.floor((room-100)*.8)));
      const excerpt=memory.join("\n");
      if(available>100) {
        const summary=excerpt.length>available?excerpt.slice(0,Math.floor(available*.28))+"\n…\n"+excerpt.slice(-Math.floor(available*.65)):excerpt;
        excerpts.push({role:"user",content:note+summary},{role:"assistant",content:"I will preserve confirmed decisions and check outstanding work."});
      } else system+="\nEarlier context shortened.";
    }
    return [...(system?[{role:"system",content:system}]:[]),...excerpts,...history,user,...recent,...tail];
  }
  function messageReader() {
    const calls=new Map();
    let content="";
    return {
      push(part) {
        if(typeof part?.content==="string") content+=part.content;
        for(const [i,item] of (Array.isArray(part?.tool_calls)?part.tool_calls:[]).entries()) {
          const index=item?.index ?? i;
          if(!Number.isInteger(index) || index<0 || index>32) throw Error("Invalid tool index.");
          const c=calls.get(index) || {name:"",arguments:"",id:""};
          if(typeof item?.id==="string") c.id=item.id;
          c.name+=item?.function?.name || "";
          c.arguments+=typeof item?.function?.arguments==="object"?JSON.stringify(item.function.arguments):item?.function?.arguments || "";
          if(c.name.length>128 || c.arguments.length>500000) throw Error("Tool call is too large.");
          calls.set(index,c);
        }
      },
      result() {return {content,calls:[...calls].sort((a,b)=>a[0]-b[0]).map(([,c])=>c)};}
    };
  }
  return {defaults,settings,limits,available,measure,accumulate,fit,messageReader};
})();
if (typeof module!=="undefined") module.exports=conversation;
