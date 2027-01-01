const { test } = require('node:test');
const assert = require('node:assert/strict');
const { matchingModels, inventoryName, nodeInventory, matchingAliases } = require('../../src/Mango/wwwroot/model-inventory.js');

test('the unfiltered inventory includes every deployment, including peers without observations', () => {
  const models = Array.from({ length: 50 }, (_, i) => ({ id: 'deployment-' + i }));
  models[0].desired = { alias: 'Peer draft' };
  assert.deepEqual(matchingModels(models, '', '', []).map(row => row.item), models);
  assert.equal(inventoryName(models[1]), 'deployment-1');
  assert.equal(matchingModels(models, 'peer draft', 'unknown', [])[0].item, models[0]);
  assert.equal(matchingModels(models, 'deployment-49', '', [])[0].item, models[49]);
});

test('view filters combine reported operations, input capabilities and residency across owners', () => {
  const local = { id: 'one', local: { instance: { busy: true }, model: { inputs: ['image'], operations: ['chat'], tools: true } } };
  const peer = { id: 'two', observed: { loaded: true, operations: ['images'], clientTools: true, providerIdentifiers: ['Peer/Native'] } };
  const unloaded = { id: 'three', local: { model: { operations: ['chat'] } } };
  const models = [local, peer, unloaded], before = structuredClone(models);
  const ids = (query, mode, filters) => matchingModels(models, query, mode, filters).map(row => row.item.id);
  assert.deepEqual(ids('', 'loaded', ['tools']), ['one', 'two']);
  assert.deepEqual(ids('', 'loaded', ['tools', 'imageInput']), ['one']);
  assert.deepEqual(ids('peer/native', '', ['images']), ['two']);
  assert.deepEqual(ids('', 'unloaded', ['chat']), ['three']);
  assert.deepEqual(models, before);
});

test('one node shows repeat profiles and drops unobserved peer deployments', () => {
  const endpoints = ['a','b'].map((id, index) => ({ id, profile: 'generic', address: 'http://localhost:' + (8000 + index) }));
  const catalog = { endpoints, models: ['a','b','a'].map((endpointId, index) =>
    ({ endpointId, id: String(index), model: { displayName: 'Same name' } })) };
  const network = {
    models: ['0','1','old'].map(deployment => ({ deployment, owner: 'peer' })),
    catalogs: [{ node: 'peer', providers: [endpoints[0]], models: [{ id: '0', endpoint: 'a' }, { id: '1', endpoint: 'b' }] }],
    providerIntents: [{ ...endpoints[1], owner: 'peer' }]
  };
  const profiles = { generic: 'Generic endpoint' };
  const rows = nodeInventory(catalog, network, 'here', true, profiles);
  assert.deepEqual(rows.map(row => row.endpointId), ['a','b','a']);
  assert.notEqual(rows[0].providerHue, rows[1].providerHue);
  assert.equal(rows[0].providerHue, rows[2].providerHue);
  assert.equal(rows[0].desired, undefined);
  assert.deepEqual(matchingModels(rows, '8001', '', []).map(row => row.item.id), ['1']);
  const remote = nodeInventory(catalog, network, 'peer', false, profiles);
  assert.deepEqual(remote.map(row => row.providerLabel), ['Generic endpoint · localhost:8000', 'Generic endpoint · localhost:8001']);
  assert.equal(remote[0].local, undefined);
  network.catalogs[0].models = [];
  assert.deepEqual(nodeInventory(catalog, network, 'peer', false, profiles), []);
  network.catalogs[0].models.push({ id: 'old', endpoint: 'a', displayName: 'Returning model' });
  const [returned] = nodeInventory(catalog, network, 'peer', false, profiles);
  assert.equal(returned.desired, network.models[2]);
  assert.equal(inventoryName(returned), 'Returning model');
  endpoints.reverse();
  assert.equal(nodeInventory(catalog, null, 'local', true, profiles)[0].providerHue, rows[0].providerHue);
});

test('alias choices use both modality sets across hosts and keep the original spelling', () => {
  const target = { inputs: ['text','image'], outputs: ['text'] };
  const text = { inputs: ['text'], outputs: ['text'] };
  const catalog = { models: [{ id: 'same', alias: 'Vision-Fast', model: target }, { id: 'other', alias: 'text', model: text }] };
  const models = [
    { id: 'same', inputs: ['image','text'], outputs: ['text'], context: 4096, tools: true },
    { id: 'repeat', ...target }, { id: 'wrong-in', ...text },
    { id: 'wrong-out', ...target, outputs: ['text','image'] },
    { id: 'unknown', inputs: ['text','image'] }, { id: 'native', ...target, providerIdentifiers: ['native-id'] }
  ];
  const network = {
    localNode: { id: 'self' },
    models: models.map(({ id }, index) => ({ owner: 'peer', deployment: id,
      alias: ['Vision-Large','VISION-FAST','text-2','draw','unknown',null][index] })),
    catalogs: [{ node: 'peer', models }]
  };
  assert.deepEqual(matchingAliases(target, catalog, null), ['Vision-Fast']);
  assert.deepEqual(matchingAliases(target, catalog, network), ['Vision-Fast','Vision-Large']);
  assert.deepEqual(matchingAliases(text, catalog, network), ['text','text-2']);
  assert.deepEqual(matchingAliases(undefined, catalog, network), []);
  assert.deepEqual(matchingAliases({ inputs: [], outputs: [] }, catalog, network), []);
  assert.deepEqual(target.inputs, ['text','image']);
});
