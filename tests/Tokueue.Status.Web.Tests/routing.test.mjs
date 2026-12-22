import assert from 'node:assert/strict'
import { test } from 'node:test'
import { buildRoutingMap, modelKey, matchesRoute, sourceLabels } from '../../src/Tokueue.Status.Web/src/routing.js'

const rigs = [
  { rig: 'east', models: [{ model: 'local' }, { model: 'idle' }] },
  { rig: 'west', models: [{ model: 'local' }] }
]
const routes = [
  { source: 'studio', rig: 'east', model: 'local', phase: 'running', count: 2 },
  { source: 'worker', rig: 'west', model: 'local', phase: 'preparing', count: 1 },
  { source: 'studio', rig: null, model: null, phase: 'queued', count: 3 }
]
const live = { rigs, sources: [{ source: 'studio' }, { source: 'worker' }], routes }

test('route projection keeps identical model names on different rigs distinct and unplaced work ends at the router', () => {
  const filter = { source: 'studio', rig: '', model: '' }
  const graph = buildRoutingMap(live, filter)
  assert.deepEqual(graph.nodes.filter(node => node.kind === 'model').map(node => node.key),
    [modelKey('east', 'local'), modelKey('east', 'idle'), modelKey('west', 'local')])
  const active = graph.paths.filter(path => path.selected)
  assert.deepEqual(active.map(path => path.phase), ['running', 'queued'])
  assert.match(active.find(path => path.phase === 'queued').d, /340 [\d.]+$/)
  assert.doesNotMatch(active.find(path => path.phase === 'queued').d, /594|840/)
  assert.equal(graph.paths.filter(path => path.phase === 'idle').length, 1)
  assert.deepEqual(graph.markers.map(marker => marker.label), ['2R', '3Q'])
  assert.deepEqual(routes.filter(route => matchesRoute(route, { rig: 'west', model: 'local' })), [routes[1]])
})

test('an absent selected source stays available to clear and safely highlights no route', () => {
  const filter = { source: 'gone', rig: '', model: '' }
  assert.deepEqual(sourceLabels(live, filter.source), ['studio', 'worker', 'gone'])
  const graph = buildRoutingMap(live, filter)
  assert.equal(graph.paths.some(path => path.selected), false)
  assert.equal(graph.markers.length, 0)
  assert.equal(buildRoutingMap(null, filter), null)
})

test('inventory respects rig filters, preserves exclusions and distinguishes unknown from zero', async () => {
  const { inventoryRows } = await import('../../src/Tokueue.Status.Web/src/routing.js')
  assert.deepEqual(inventoryRows(null, ''), [])
  const inventory = [{ nodeId: 'west', inventory: [{ state: 'busy', busy: 1, total: 2 }] },
    { nodeId: 'east', inventory: [{ reason: 'unsafe_id' }, { state: 'resident', busy: 0, total: 2 }] }]
  inventory[0].aliases = ['west', 'backup']
  assert.deepEqual(inventoryRows(inventory, 'backup'), inventoryRows(inventory, 'west'))
  assert.equal(inventoryRows(inventory, '').length, 3)
  assert.deepEqual(inventoryRows(inventory, 'east').map(row => [row.reason, row.slots]), [['unsafe_id', '—'], [undefined, '0 / 2']])
})

test('removed routes stay connected while a request drains', () => {
  const running = { ...live, rigs: [{ rig: 'east', models: [] }, rigs[1]] }
  const graph = buildRoutingMap(running, {})
  assert.ok(graph.paths.every(p => !/undefined|NaN/.test(p.d)))
  assert.equal(graph.nodes.filter(node => node.key === modelKey('east', 'local')).length, 1)
})

test('empty or failing nodes stay visible alongside populated inventories', async () => {
  const { inventoryRows } = await import('../../src/Tokueue.Status.Web/src/routing.js')
  const rows = inventoryRows([{ nodeId: 'west', inventory: [], issue: 'probe_failed' },
    { nodeId: 'east', inventory: [{ model: 'coder' }] }], '')
  assert.deepEqual(rows.map(row => row.rig), ['west', 'east'])
  assert.equal(rows[0].issue, 'probe_failed')
  assert.equal(rows[0].state, 'unknown')
})

test('capacity rows show shared rig pressure and explain zero or unknown capacity without a selection', async () => {
  const { dispatchRows, waitReason } = await import('../../src/Tokueue.Status.Web/src/routing.js')
  const fleet = [{ rig: 'east', slots: { busy: 1, capacity: 2, reserved: 1 }, models: [
    { model: 'coder', dispatchableSlots: 1 },
    { model: 'other', dispatchableSlots: 0, blockedReason: 'memory_limit' },
  ] }, { rig: 'west', slots: {}, models: [{ model: 'other', dispatchableSlots: null, blockedReason: 'stale_observations' }] }]
  assert.deepEqual(dispatchRows(null, {}), [])
  assert.deepEqual(dispatchRows(fleet, {}).map(row => [row.model, row.dispatchableSlots, row.reason]),
    [['coder', 1, 'Ready'], ['other', 0, 'Memory budget or residency limit'], ['other', null, 'Fleet observations stale']])
  assert.equal(dispatchRows(fleet, { rig: 'east', model: 'coder' })[0].slots.busy, 1)
  assert.equal(dispatchRows(fleet, { rig: 'east', model: 'coder' }).length, 1)
  assert.equal(waitReason('rig_full'), 'All rig slots in use')
  assert.equal(waitReason('model_full'), 'All model slots in use')
  assert.equal(waitReason('unrecognized'), 'Reason unavailable')
})

test('capacity rows distinguish model preparation and missing capacity from a ready worker', async () => {
  const { dispatchRows } = await import('../../src/Tokueue.Status.Web/src/routing.js')
  const rows = dispatchRows([{ rig: 'east', models: [
    { model: 'loading', state: 'loading', dispatchableSlots: 1 },
    { model: 'cold', state: 'cold', dispatchableSlots: 1 },
    { model: 'unknown' },
  ] }], {})
  assert.deepEqual(rows.map(row => row.reason), ['Loading', 'Requires load', '—'])
})
