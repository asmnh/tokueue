import assert from 'node:assert/strict'
import { test } from 'node:test'
import { createStatusState, refreshDelay } from '../../src/Tokueue.Status.Web/src/stores/status.js'

test('live refresh retains the last good fleet snapshot through failure and refreshes health independently', async () => {
  let failed = false
  let pass = 0
  const store = createStatusState(async endpoint => {
    if (endpoint === 'health') return { routerReady: !failed }
    if (failed) throw new Error('test outage')
    return { queued: ++pass }
  })
  await store.refreshLive()
  assert.equal(store.live.value.data.queued, 1)
  assert.equal(store.health.value.data.routerReady, true)
  const lastGood = store.live.value.receivedAt

  failed = true
  await store.refreshLive()
  assert.equal(store.live.value.data.queued, 1)
  assert.equal(store.live.value.receivedAt, lastGood)
  assert.equal(store.live.value.error, true)
  assert.equal(store.health.value.data.routerReady, false)

  failed = false
  await store.refreshLive()
  assert.equal(store.live.value.data.queued, 2)
  assert.equal(store.live.value.error, false)
})

test('rig-scoped model selection filters requests and discards a late result for the prior source', async () => {
  let pending
  let previousSignal
  const queries = []
  const store = createStatusState(async (endpoint, filters, signal) => {
    assert.equal(endpoint, 'running')
    queries.push(filters)
    if (filters.source === 'studio') {
      previousSignal = signal
      return new Promise(resolve => { pending = resolve })
    }
    return { requests: [{ source: filters.source, rig: filters.rig, model: filters.model }] }
  })
  const earlier = store.selectRoute({ source: 'studio' })
  await Promise.resolve()
  await store.selectRoute({ source: 'worker', rig: 'west', model: 'local' })
  assert.equal(previousSignal.aborted, true)
  pending({ requests: [{ source: 'studio' }] })
  await earlier
  assert.deepEqual(store.running.value.data.requests, [{ source: 'worker', rig: 'west', model: 'local' }])
  await store.selectRoute({ rig: 'east' })
  assert.deepEqual(queries.at(-1), { source: 'worker', rig: 'east', model: '' })
  await store.clearRoute()
  assert.deepEqual(queries.at(-1), { source: '', rig: '', model: '' })
})

test('a failed filter change never presents the previous query as a match', async () => {
  const store = createStatusState(async (endpoint, filters) => {
    assert.equal(endpoint, 'queue')
    if (filters.mode === 'async') throw new Error('request failed')
    return { classes: [{ depth: 7 }] }
  })
  await store.refreshQueue()
  assert.equal(store.queue.value.data.classes[0].depth, 7)
  await store.selectQueue({ mode: 'async' })
  assert.equal(store.queue.value.data, null)
  assert.equal(store.queue.value.error, true)
})

test('period changes drop obsolete data and use the server observation clock for refresh', async () => {
  const store = createStatusState(async (_, filters) => ({ period: filters.period, sources: [{ source: 'local' }] }))
  await store.selectHistoryPeriod('today')
  store.historySource.value = 'local'
  await store.selectHistoryPeriod('week')
  await store.selectPerformancePeriod('month')
  assert.equal(store.history.value.data.period, 'week')
  assert.equal(store.historySource.value, 'local')
  assert.equal(store.performance.value.data.period, 'month')
  assert.equal(refreshDelay({ observedAt: '2026-12-06T12:04:57Z', nextRefreshAt: '2026-12-06T12:05:00Z' }), 3100)
  assert.equal(refreshDelay(null), 10000)
})

test('poll requests coalesce and stopping a store aborts pending requests', async () => {
  const calls = new Map()
  const store = createStatusState((endpoint, _, signal) => {
    assert.equal(calls.has(endpoint), false)
    calls.set(endpoint, signal)
    return new Promise((_, reject) => signal.addEventListener('abort', () => reject(signal.reason), { once: true }))
  })
  store.start()
  try {
    store.start()
    store.refreshLive()
    await Promise.resolve()
    assert.equal(calls.size, 6)
    assert.equal(store.live.value.pending, true)
  } finally {
    store.stop()
    assert.equal([...calls.values()].every(signal => signal.aborted), true)
    assert.equal(store.live.value.pending, false)
  }
})

test('withdrawn group filters clear and model filters survive only through draining', async () => {
  const live = { modelGroups: ['default'], rigs: [{ rig: 'east', models: [] }],
    routes: [{ rig: 'east', model: 'removed' }] }
  const store = createStatusState(async endpoint => endpoint === 'live' ? live : {})
  await store.selectQueue({ modelGroup: 'removed', mode: 'async' })
  await store.selectRoute({ rig: 'east', model: 'removed' })
  await store.refreshLive()
  assert.equal(store.queueFilters.value.modelGroup, '')
  assert.equal(store.queueFilters.value.mode, 'async')
  assert.equal(store.route.value.model, 'removed')
  live.routes = []
  await store.refreshLive()
  assert.equal(store.route.value.model, '')
  assert.equal(store.route.value.rig, 'east')
})

test('request toggles survive route selection and clearing', async () => {
  let query
  const store = createStatusState(async (_, filters) => { query = filters })
  await store.selectRoute({ queued: true, past: true })
  await store.selectRoute({ source: 'app' })
  await store.clearRoute()
  assert.equal(query.queued, true)
  assert.equal(query.past, true)
})
