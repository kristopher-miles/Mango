const { test } = require("node:test");
const assert = require("node:assert/strict");
const { activityPoll, requestColors } = require("../../src/Mango/wwwroot/network-activity.js");
const { NetworkHistory, points } = require("../../src/Mango/wwwroot/network-history.js");
const time = seconds => new Date(1700000000000 + seconds * 1000).toISOString();
function report(t, fields = {}) {
  return { id: "a", name: "Alpha", observedAt: time(t), role: "contributor", running: 1, waiting: 2,
    servingSlots: 8, availableSlots: 3, counterEpoch: "boot", completedRequests: t,
    promptTokensTotal: t * 100, outputTokensTotal: t * 20, promptTokensUnreported: 0, outputTokensUnreported: 0, ...fields };
}
const add = (h,t,nodes,missing=[]) => h.add({ observedAt: time(t), nodes, missing }, 5);
const values = (h,id,key,device) => points(h.frames,id,key,device).map(p=>p.value);

test("key colors follow names through refreshes, reordering and palette overflow", () => {
  const color = requestColors();
  assert.equal(color(undefined), null);
  const names = Array.from({ length: 40 }, (_, i) => "Client " + i);
  const initial = names.map(color);
  assert.equal(new Set(initial).size, names.length);
  assert.deepEqual(names.toReversed().map(color), initial.toReversed());
  assert.equal(requestColors()("Another first client"), initial[0]);
});

test("gauges use actual, distinct samples; fleet subtotals break when coverage changes", () => {
  const h=new NetworkHistory(), leech={ id:"b", role:"leech", running:0, waiting:1, servingSlots:12, availableSlots:12 };
  add(h,0,[report(0),report(0,leech)]);
  assert.equal(add(h,0,[report(0)]),false);
  add(h,5,[report(5)],[{id:"b"}]);
  add(h,10,[report(10),report(10,leech)]);
  assert.deepEqual(values(h,null,"slots"),[8,8,8]);
  assert.deepEqual(values(h,null,"available"),[3,3,3]);
  assert.deepEqual(values(h,null,"waiting"),[3,2,3]);
  assert.deepEqual(values(h,"b","waiting"),[1,null,1]);
  const fleet=points(h.frames,null,"waiting");
  assert.deepEqual(fleet.map(p=>p.partial),[false,true,false]);
  assert.ok(fleet[1].gap && fleet[2].gap);
  assert.equal(h.frames[0].at, Date.parse(time(0)));
});

test("throughput uses comparable completion counters and reports partial or missing measurements", () => {
  const h=new NetworkHistory();
  add(h,0,[report(0)]);
  add(h,5,[report(5)]);
  add(h,10,[report(10,{promptTokensUnreported:1,outputTokensUnreported:1,outputTokensTotal:100})]);
  add(h,15,[report(15,{counterEpoch:"restart"})]);
  add(h,20,[report(20,{counterEpoch:"restart",outputTokensTotal:10})]);
  assert.deepEqual(values(h,"a","prompt"),[null,100,100,null,100]);
  assert.deepEqual(values(h,"a","output"),[null,20,null,null,null]);
  assert.equal(points(h.frames,"a","prompt")[2].partial,true);
  assert.deepEqual(values(h,"a","completions"),[null,60,60,null,60]);
  const old=new NetworkHistory();
  add(old,0,[report(0,{counterEpoch:undefined,outputTokensLast10Minutes:5000})]);
  add(old,5,[report(5,{counterEpoch:undefined,outputTokensLast10Minutes:5500})]);
  assert.deepEqual(values(old,"a","output"),[null,null]);
});

test("counter intervals never cross a hidden page, delayed poll, missing report or repeated peer timestamp", () => {
  const h=new NetworkHistory();
  add(h,0,[report(0)]); h.pause(); add(h,5,[report(5)]);
  add(h,10,[report(10)]); add(h,45,[report(45)]);
  add(h,50,[],[{id:"a"}]); add(h,55,[report(55)]);
  add(h,60,[report(55)]); add(h,65,[report(65)]); add(h,70,[report(70)]);
  assert.deepEqual(values(h,"a","output"),[null,null,20,null,null,null,null,null,20]);
  assert.equal(h.frames[1].gap,true);
  assert.equal(h.frames[3].gap,true);
});

test("resource histories retain per-device identity, true sample ages, gaps and deduplicated sensor observations", () => {
  const h=new NetworkHistory(), gib=2**30;
  const devices=[
    {id:"one",name:"GPU",totalBytes:8*gib,usedBytes:2*gib,availableBytes:4*gib},
    {id:"two",name:"GPU",totalBytes:24*gib,usedBytes:15*gib,availableBytes:6*gib}
  ];
  const reading=(t,sample,extra={})=>report(t+600,{resourceObservedAt:time(sample+600),cpuPercent:0,gpuPercent:12,
    ramUsedBytes:8*gib,ramTotalBytes:16*gib,vram:devices,...extra});
  add(h,10,[reading(10,9)]); add(h,15,[reading(15,9)]); add(h,20,[reading(20,18)]);
  add(h,25,[],[{id:"a"}]); add(h,30,[reading(30,29,{vram:[devices[0]]})]);
  assert.deepEqual(values(h,"a","cpu"),[0,0,null,0]);
  assert.deepEqual(values(h,"a","ram"),[50,50,null,50]);
  assert.deepEqual(values(h,"a","used","two"),[15,15,null,null]);
  assert.deepEqual(values(h,"a","headroom","one"),[4,4,null,4]);
  assert.deepEqual(points(h.frames,"a","cpu").map(p=>p.at),[9,18,25,29].map(t=>Date.parse(time(t))));
  add(h,50,[reading(50,20)]);
  assert.equal(values(h,"a","cpu").at(-1),null);
});

test("only the last ten minutes of observations are retained at the fastest supported poll", () => {
  const h = new NetworkHistory();
  for (let t=0;t<900;t+=2) add(h,t,[report(t)]);
  assert.equal(h.frames.length,301);
  assert.equal(h.frames[0].at,h.frames.at(-1).at-600000);
});

test("activity polls only while visible, aborts and discards obsolete reads, and never overlaps a flight", async () => {
  let visible = false, seconds = 5;
  const jobs = [], reads = [], received = [], errors = [];
  const sync = activityPoll({ visible: () => visible, interval: () => seconds,
    read: signal => new Promise((resolve, reject) => reads.push({ signal, resolve, reject })),
    receive: data => received.push(data), fail: error => errors.push(error.message),
    schedule: (fn, delay) => { const job = { fn, delay }; jobs.push(job); return job; },
    cancel: job => { if (jobs.includes(job)) jobs.splice(jobs.indexOf(job), 1); }
  });
  sync();
  assert.equal(reads.length, 0);
  visible = true; sync(); sync();
  assert.equal(reads.length, 1);
  visible = false; sync();
  assert.equal(reads[0].signal.aborted, true);
  visible = true; sync();
  assert.equal(reads.length, 1);
  reads[0].resolve("stale");
  await Promise.resolve();
  assert.deepEqual(received, []);
  assert.equal(jobs[0].delay, 0);
  jobs.shift().fn();
  reads[1].resolve("current");
  await Promise.resolve();
  assert.deepEqual(received, ["current"]);
  assert.equal(jobs[0].delay, 5000);
  seconds = 12;
  jobs.shift().fn();
  reads[2].reject(new Error("unavailable"));
  await Promise.resolve();
  assert.deepEqual(errors, ["unavailable"]);
  assert.equal(jobs[0].delay, 12000);
  visible = false; sync();
  assert.equal(jobs.length, 0);
});
