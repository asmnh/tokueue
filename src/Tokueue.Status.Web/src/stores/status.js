import { defineStore } from 'pinia'
import { computed, ref, shallowRef } from 'vue'
import { fetchStatus } from '../statusApi.js'

const liveInterval = 2000
const defaultPeriod = 'last24Hours'

function resource(request, endpoint) {
  const state = shallowRef({ data: null, error: false, pending: false, receivedAt: null })
  let active
  let currentKey

  function refresh(filters = {}) {
    const key = JSON.stringify(filters)
    if (active?.key === key) return active.promise

    active?.controller.abort()
    const previous = currentKey === key ? state.value : { data: null, receivedAt: null }
    currentKey = key
    state.value = { ...previous, error: previous.error ?? false, pending: true }

    const read = { key, controller: new AbortController() }
    active = read
    // Resolve through a microtask so the same key can share an in-flight call even if the request throws synchronously.
    read.promise = Promise.resolve().then(async () => {
      if (active !== read) return false
      try {
        const data = await request(endpoint, filters, read.controller.signal)
        if (active !== read) return false
        state.value = { data, error: false, pending: false, receivedAt: Date.now() }
        return true
      } catch {
        if (active !== read) return false
        state.value = { data: previous.data, error: true, pending: false, receivedAt: previous.receivedAt }
        return false
      } finally {
        if (active === read) active = undefined
      }
    })
    return read.promise
  }

  function cancel() {
    active?.controller.abort()
    active = undefined
    state.value = { ...state.value, pending: false }
  }

  return { state, refresh, cancel }
}

export function refreshDelay(snapshot) {
  if (!snapshot) return 10000
  return Math.max(250, Date.parse(snapshot.nextRefreshAt) - Date.parse(snapshot.observedAt) + 100)
}

export function createStatusState(request = fetchStatus) {
  const fleet = resource(request, 'live')
  const readiness = resource(request, 'health')
  const executions = resource(request, 'running')
  const waits = resource(request, 'queue')
  const submissions = resource(request, 'history')
  const models = resource(request, 'models')

  const route = ref({ source: '', rig: '', model: '' })
  const queueFilters = ref({ modelGroup: '', mode: '' })
  const historyPeriod = ref(defaultPeriod)
  const performancePeriod = ref(defaultPeriod)
  const historySource = ref('')
  const now = ref(Date.now())
  let liveTimer
  let ageTimer
  let historyTimer
  let performanceTimer

  const snapshotAge = computed(() => fleet.state.value.receivedAt == null
    ? null
    : Math.max(0, (now.value - fleet.state.value.receivedAt) / 1000))
  const stale = computed(() => fleet.state.value.error
    || (fleet.state.value.data != null && (!fleet.state.value.data.fleet?.fresh || snapshotAge.value > 6)))

  async function refreshLive() {
    const [ok] = await Promise.all([fleet.refresh(), readiness.refresh()])
    if (!ok) return
    const live = fleet.state.value.data
    const group = queueFilters.value.modelGroup
    if (group && live.modelGroups && !live.modelGroups.includes(group)) {
      await selectQueue({ modelGroup: '' })
    }
    const { rig, model } = route.value
    if (model && live.rigs && !live.rigs.some(item => item.rig === rig && item.models.some(m => m.model === model))
      && !live.routes.some(item => item.rig === rig && item.model === model)) {
      await selectRoute({ model: '' })
    }
  }

  function refreshRunning() {
    return executions.refresh({ ...route.value })
  }

  function refreshQueue() {
    return waits.refresh({ ...queueFilters.value })
  }

  function selectRoute(filters) {
    const current = route.value
    const next = { ...current, ...filters }
    if ('rig' in filters && filters.rig !== current.rig && !('model' in filters)) next.model = ''
    route.value = next
    return refreshRunning()
  }

  function clearRoute() {
    return selectRoute({ source: '', rig: '', model: '' })
  }

  function selectQueue(filters) {
    queueFilters.value = { ...queueFilters.value, ...filters }
    return refreshQueue()
  }

  async function refreshHistory() {
    clearTimeout(historyTimer)
    const period = historyPeriod.value
    const ok = await submissions.refresh({ period })
    if (period !== historyPeriod.value) return
    if (ok && !submissions.state.value.data.sources.some(item => item.source === historySource.value)) {
      historySource.value = ''
    }
    if (liveTimer != null) {
      clearTimeout(historyTimer)
      historyTimer = setTimeout(refreshHistory, refreshDelay(ok ? submissions.state.value.data : null))
    }
  }

  async function refreshPerformance() {
    clearTimeout(performanceTimer)
    const period = performancePeriod.value
    const ok = await models.refresh({ period })
    if (liveTimer != null && period === performancePeriod.value) {
      clearTimeout(performanceTimer)
      performanceTimer = setTimeout(refreshPerformance, refreshDelay(ok ? models.state.value.data : null))
    }
  }

  function selectHistoryPeriod(period) {
    historyPeriod.value = period
    return refreshHistory()
  }

  function selectPerformancePeriod(period) {
    performancePeriod.value = period
    return refreshPerformance()
  }

  function poll() {
    refreshLive()
    refreshRunning()
    refreshQueue()
  }

  function start() {
    if (liveTimer != null) return
    liveTimer = setInterval(poll, liveInterval)
    ageTimer = setInterval(() => { now.value = Date.now() }, 1000)
    poll()
    refreshHistory()
    refreshPerformance()
  }

  function stop() {
    clearInterval(liveTimer)
    clearInterval(ageTimer)
    clearTimeout(historyTimer)
    clearTimeout(performanceTimer)
    liveTimer = undefined
    for (const endpoint of [fleet, readiness, executions, waits, submissions, models]) endpoint.cancel()
  }

  return {
    live: fleet.state, health: readiness.state, running: executions.state, queue: waits.state,
    history: submissions.state, performance: models.state, route, queueFilters, historyPeriod, performancePeriod,
    historySource, snapshotAge, stale, refreshLive, refreshRunning, refreshQueue, selectRoute, clearRoute,
    selectQueue, selectHistoryPeriod, selectPerformancePeriod, start, stop,
  }
}

export const useStatusStore = defineStore('status', () => createStatusState())
