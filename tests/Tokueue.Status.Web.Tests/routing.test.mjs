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
