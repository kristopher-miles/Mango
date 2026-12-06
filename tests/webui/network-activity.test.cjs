const { test } = require("node:test");
const assert = require("node:assert/strict");
const { totals, traffic, activityPoll } = require("../../src/Mango/wwwroot/network-activity.js");

test("network capacity sums effective contributor slots and distinguishes unknown, partial and zero readings", () => {
  const leech = { role: "leech", availableSlots: 12, servingSlots: 12, vram: [{ availableBytes: 400 }] };
  const node = { role: "contributor", availableSlots: 2, servingSlots: 3, vram: [{ availableBytes: 0, totalBytes: 100 }],
    loadedModels: ["mango", "mango"], promptTokensLast10Minutes: 0, outputTokensLast10Minutes: null };
  const result = totals([node, leech, { ...node, availableSlots: 0, loadedModels: ["mango"], vram: [] }]);
  assert.deepEqual(result.available, { value: 2, partial: false });
  assert.equal(result.slots.value, 6);
  assert.deepEqual(result.headroom, { value: 0, partial: true });
  assert.deepEqual(result.prompt, { value: 0, partial: true });
  assert.equal(result.output.value, null);
  assert.deepEqual([...result.models], [["mango", 2]]);
  assert.equal(result.modelsUnknown, true);
  assert.equal(totals([leech]).slots.value, 0);
  assert.equal(totals([leech]).headroom.value, null);
  assert.equal(totals([]).available.value, null);
});

test("flows connect the actual ingress and owner, including a missing ingress and local service", () => {
  const nodes = [{ id: "l", name: "Ingress", role: "leech" }, { id: "w", name: "Worker", requests: [
    { origin: "l", state: "running" }, { origin: "l", state: "completed" }, { origin: "w", state: "waiting" },
    { origin: "gone", state: "completed" }, { origin: null, state: "completed" }
  ] }];
  const { routes, byNode } = traffic(nodes, [{ id: "gone", name: "Away" }]);
  assert.equal(routes.length, 4);
  assert.deepEqual(routes[0], { origin: "Ingress", destination: "Worker", states: { running: 1, completed: 1 }, active: 1, at: 0 });
  assert.equal(routes.at(-1).origin, "Unknown ingress");
  assert.equal(routes[2].origin, "Away");
  assert.deepEqual(byNode.get("l").map(x => x.incoming), [false, false]);
  assert.equal(byNode.get("w").length, 5);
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
