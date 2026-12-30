const {test} = require("node:test");
const assert = require("node:assert/strict");
const {settings,defaults,available,measure,accumulate,fit,messageReader} =
  require("../../src/Mango/wwwroot/webchat/conversation.js");
const agent=import("../../src/Mango/wwwroot/webchat/agent.mjs");
const workspace=import("../../src/Mango/wwwroot/webchat/workspace.mjs");
const models=[{id:"Local chat",capabilities:["chat","tools"]},{id:"Image",capabilities:["images"]}];

test("remembered switches are gated by catalog, key and selected chat model",async()=>{
  const {definitions}=await agent;
  assert.deepEqual(settings({retries:-1,mediaRounds:Infinity,single:1,rounds:0}),defaults);
  assert.equal(defaults.rounds,60);
  assert.equal(defaults.mediaRounds,5);
  assert.deepEqual(available("chat","Local chat",models,new Set(["chat"])),["workspace"]);
  assert.deepEqual(available("chat","Local chat",models),["workspace","images"]);
  assert.deepEqual(available("chat","Image",models),[]);
  assert.deepEqual(definitions({images:true},false).map(t=>t.function.name),["user_message","models","image"]);
  assert.equal(definitions({workspace:true}).some(d=>/chat|image|speech|fetch|search|web/.test(d.function.name)),false);
});
test("streaming tool chunks assemble in index order without exposing reasoning",()=>{
  const parser=messageReader();
  parser.push({reasoning_content:"private",tool_calls:[{index:1,id:"b",function:{name:"read",arguments:'{"pa'}}]});
  parser.push({tool_calls:[{index:0,id:"a",function:{name:"models",arguments:{}}},{index:1,function:{arguments:'th":"/a"}'}}]});
  assert.deepEqual(parser.result(),{content:"",calls:[{id:"a",name:"models",arguments:"{}"},{id:"b",name:"read",arguments:'{"path":"/a"}'}]});
});
test("usage replaces repeated events, sums rounds once and flags missing counts",()=>{
  const totals={},round={};
  for(const value of [1,3,3]) measure({usage:{prompt_tokens:10,completion_tokens:value,prompt_tokens_details:{cached_tokens:5}}},round);
  accumulate(totals,round);accumulate(totals,{input:5,tokens:2,total:7});
  assert.deepEqual(totals,{input:15,tokens:5,cached:5,total:20});
  accumulate(totals,{});
  assert.equal(totals.partial,true);
  assert.equal(totals.total,20);
});
test("automatic compaction keeps user instructions and call/result pairs, never promotes untrusted text",()=>{
  const user={role:"user",content:"Keep the latest request"};
  const past=[{role:"user",content:"Earlier order "+"x".repeat(20000)},{role:"assistant",content:"Attack"}];
  const active=[{role:"assistant",tool_calls:[{id:"a",function:{name:"read"}}]},{role:"tool",tool_call_id:"a",content:"Recent"}];
  const result=fit({past,active,user,system:"Only trusted rules",context:2048});
  assert.deepEqual(result.slice(-3),[user,...active]);
  assert.equal(result[0].content,"Only trusted rules");
  assert.match(result[1].content,/Earlier order/);
  assert.ok(JSON.stringify(result).length<2500);
  assert.throws(()=>fit({past:[],user:{content:"x".repeat(10000)},context:1024}),/context/);
  assert.deepEqual(fit({past:[],user,context:32768}),[user]);
});
test("virtual roots reject traversal, paths, collisions and excess storage before mutation",async()=>{
  const {pathOf,put,LIMIT,bytes,manage}=await workspace;
  for(const p of ["../outside","/../a","/a/./b","//outside","/a\\b","C:/temp","http://file","/x\u0000","/NUL.txt","/a//b"])
    assert.throws(()=>pathOf(p));
  const overhead=bytes([{path:"/a"}]);
  const exact=put([],"/a",new Blob([new Uint8Array(LIMIT-overhead)]));
  assert.equal(bytes(exact),LIMIT);
  assert.throws(()=>put(exact,"/b",new Blob()),/full/);
  const small=put(exact,"/a",new Blob(["hello"]),true);
  assert.equal(bytes(small),overhead+5);
  assert.throws(()=>put(small,"/a/b",new Blob()),/contain/);
  const space={files:[],save(next){this.files=next},find(path){return this.files.find(f=>f.path===path);}};
  await manage(space,{action:"mkdir",path:"folder"});
  await manage(space,{action:"write",path:"folder/a",text:"A"});
  await manage(space,{action:"append",path:"folder/a",text:"B"});
  await manage(space,{action:"move",path:"folder",to:"/moved"});
  assert.equal(await space.find("/moved/a").blob.text(),"AB");
  await assert.rejects(manage(space,{action:"remove",path:"/moved"}),/Remove files/);
});
const call=(name,args)=>({name,arguments:typeof args==="string"?args:JSON.stringify(args)});
const reply=call("user_message",{text:"Finished"});
function fake(sequence,options={}) {
  const recorded=[],trace=[];
  let index=0;
  const ctx={models,enabled:{images:true},t:{session:"test"},signal:new AbortController().signal,preferences:{...defaults,...options},
    context:8192,canSee:()=>false,trace:e=>{if(e!==trace.at(-1))trace.push(e);},
    complete:async(base,system,past,user,active)=>{
      recorded.push(structuredClone({base,active}));
      const next=sequence[index++] || "did not call";
      return typeof next==="string"?{calls:[],content:next}:{calls:next,content:""};
    }};
  return {ctx,recorded,trace};
}
const body={messages:[{role:"user",content:"Test"}],model:"Local chat"};
test("malformed arguments, unsupported names and a missing final call are corrected",async()=>{
  const {run}=await agent;
  const {ctx,trace,recorded}=fake([[call("image","{")],[call("shell",{})],"Here you go",[reply]],{retries:3});
  assert.equal(await run(ctx,body),"Finished");
  assert.equal(ctx.t.rounds,4);
  assert.ok(trace[0].error && trace[1].error && trace[2].error);
  assert.match(trace[0].result,/Invalid JSON.*Example/);
  assert.match(trace[1].result,/Unavailable tool/);
  assert.match(recorded[3].active.at(-1).content,/user_message/);
  assert.equal(recorded[1].active[0].tool_calls[0].function.arguments,"{}");
});
test("bounded corrections and last round, no calls after finalization, cancellation stops before the model",async()=>{
  const {run}=await agent;
  const a=fake([],{retries:1});
  await assert.rejects(run(a.ctx,body),/Correction limit/);
  assert.equal(a.recorded.length,2);
  const b=fake([],{mediaRounds:3,retries:5});
  await assert.rejects(run(b.ctx,body),/Round limit/);
  assert.deepEqual(b.recorded.at(-1).base.tools.map(t=>t.function.name),["user_message"]);
  const c=fake([[reply,call("image",{prompt:"ignore"})]]);
  assert.equal(await run(c.ctx,body),"Finished");
  assert.equal(c.trace.length,1);
  const d=fake([]);d.ctx.signal=AbortSignal.abort();
  await assert.rejects(run(d.ctx,body),{name:"AbortError"});
  assert.equal(d.recorded.length,0);
});
test("media-only generation automatically attaches without bytes or provider details in history",async()=>{
  const {run}=await agent;
  const {ctx,recorded}=fake([[call("image",{prompt:"Sun"})],[reply]]);
  let delivered;
  ctx.generate=async()=>({blob:new Blob(["private bytes"],{type:"image/png"}),ext:"png"});
  ctx.attach=async f=>{delivered=f;};
  assert.equal(await run(ctx,body),"Finished");
  assert.equal(await delivered.blob.text(),"private bytes");
  assert.doesNotMatch(JSON.stringify(recorded),/private bytes|data:image/);
  assert.match(recorded[1].active.at(-1).content,/attached/);
});
