const { test } = require("node:test");
const assert = require("node:assert/strict");
const { bodyFor, defaults, networkSample } = require("../../src/Mango/wwwroot/webchat/studio.js");
const turn = (mode, patch = {}) => ({mode, model:"selected-model", prompt:"Fruit is ripe.", files:[], settings:defaults(mode), ...patch});

test("network activity displays queue depth or the available slots reported by earlier nodes", () => {
  const nodes = [{servingSlots:2,availableSlots:1},{servingSlots:3,availableSlots:2}];
  assert.deepEqual(networkSample({nodes,waiting:0}),{kind:"queue",value:0,label:"0 queued"});
  assert.deepEqual(networkSample({nodes}),{kind:"slots",value:3,label:"3 of 5 serving slots available"});
  assert.equal(networkSample({}),null);
});

test("chat embeds text attachments and sends completed history and selected effort", async () => {
  const prior = turn("chat",{files:[new File(["North grove"],"notes.txt",{type:"text/plain"})], complete:true, output:"North."});
  const request = await bodyFor(turn("chat",{settings:{reasoning_effort:"low"}}),[prior,turn("chat",{error:"interrupted"})]);
  assert.equal(request.reasoning_effort,"low");
  assert.deepEqual(request.messages.map(m => m.role),["user","assistant","user"]);
  assert.equal(request.messages[0].content[1].text,"notes.txt\nNorth grove");
});

test("image options preserve zero, batch size and negative prompt; blank settings are omitted", async () => {
  const body = await bodyFor(turn("images",{settings:{seed:0,n:2,negative_prompt:"letters",steps:""}}),[]);
  assert.deepEqual(body,{model:"selected-model",prompt:"Fruit is ripe.",seed:0,n:2,negative_prompt:"letters",response_format:"b64_json"});
});

test("decisions keep distinct typed questions and transcription uploads its source", async () => {
  const q = {name:"ripe",type:"choice",instructions:"Pick a stage",criteria:[{name:"yes",text:"ripe"},{name:"no",text:"green"}]};
  const body = await bodyFor(turn("systemone",{settings:{questions:[q]}}),[]);
  assert.equal(body.questions.ripe.criteria.no,"green");
  await assert.rejects(bodyFor(turn("systemone",{settings:{questions:[q,q]}}),[]),/unique/);
  const source = new File(["fixture"],"sample.wav",{type:"audio/wav"});
  const form = await bodyFor(turn("transcription",{files:[source]}),[]);
  assert.equal(form.get("file").name,"sample.wav");
  assert.equal(form.get("model"),"selected-model");
});
