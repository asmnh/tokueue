export const modelKey = (rig, model) => JSON.stringify([rig, model])

export const routeKey = route => JSON.stringify([route.source, route.rig, route.model, route.phase])

export function matchesRoute(route, filter) {
  return (!filter.source || route.source === filter.source)
    && (!filter.rig || route.rig === filter.rig)
    && (!filter.model || route.model === filter.model)
}

export function sourceLabels(live, selected) {
  const sources = live?.sources.map(item => item.source) ?? []
  return selected && !sources.includes(selected) ? [...sources, selected] : sources
}

function corner(x1, y1, x2, y2) {
  const middle = (x1 + x2) / 2
  return `C ${middle} ${y1} ${middle} ${y2} ${x2} ${y2}`
}

export function buildRoutingMap(live, filter) {
  if (!live) return null
  const sources = sourceLabels(live, filter.source)
  const rigs = live.rigs.map(rig => rig.rig)
  const models = live.rigs.flatMap(rig => rig.models.map(model => ({ rig: rig.rig, model: model.model })))
  // Active leases can outlive a catalog withdrawal.
  const known = new Set(models.map(item => modelKey(item.rig, item.model)))
  for (const { rig, model } of live.routes) {
    if (rig && model && !known.has(modelKey(rig, model))) {
      models.push({ rig, model })
      known.add(modelKey(rig, model))
    }
  }
  const height = Math.max(185, 70 + 42 * Math.max(sources.length, rigs.length, models.length))
  const y = (index, length) => 50 + (height - 82) * (index + 0.5) / Math.max(1, length)
  const middle = y(0, 1)
  const sourceY = new Map(sources.map((source, index) => [source, y(index, sources.length)]))
  const rigY = new Map(rigs.map((rig, index) => [rig, y(index, rigs.length)]))
  const modelY = new Map(models.map((item, index) => [modelKey(item.rig, item.model), y(index, models.length)]))
  const activeDestinations = new Set(live.routes.map(route => modelKey(route.rig, route.model)))
  const filtering = filter.source || filter.rig || filter.model
  const paths = []
  const counts = new Map()

  for (const { rig, model } of models) {
    const key = modelKey(rig, model)
    if (activeDestinations.has(key)) continue
    const rigAt = rigY.get(rig)
    paths.push({
      key: 'idle:' + key, phase: 'idle', selected: !filtering, label: `${rig} to ${model}, idle`,
      d: `M 474 ${middle} ${corner(474, middle, 594, rigAt)} M 747 ${rigAt} ${corner(747, rigAt, 840, modelY.get(key))}`,
    })
  }

  const ordered = [...live.routes].sort((a, b) => Number(matchesRoute(a, filter)) - Number(matchesRoute(b, filter)))
  ordered.forEach((route, index) => {
    const begin = sourceY.get(route.source)
    const bend = middle + (index % 9 - 4) * 3
    const destination = modelKey(route.rig, route.model)
    const rigAt = rigY.get(route.rig)
    const modelAt = modelY.get(destination)
    const selected = matchesRoute(route, filter)
    let d = `M 212 ${begin} ${corner(212, begin, 340, bend)}`
    if (rigAt != null) {
      d += ` L 474 ${bend} ${corner(474, bend, 594, rigAt)} L 747 ${rigAt} ${corner(747, rigAt, 840, modelAt)}`
    }
    const label = `${[route.source, 'Tokueue', route.rig, route.model].filter(Boolean).join(' → ')}: ${route.count} ${route.phase}`
    paths.push({ key: routeKey(route), d, phase: route.phase, selected, label })

    if (!selected) return
    const key = route.rig ? destination : route.source
    const marker = counts.get(key) ?? { key, x: route.rig ? 814 : 231, y: (modelAt ?? begin) - 5, running: 0, preparing: 0, queued: 0 }
    marker[route.phase] += route.count
    counts.set(key, marker)
  })

  const markers = [...counts.values()].map(marker => ({
    ...marker,
    label: [marker.running && marker.running + 'R', marker.preparing && marker.preparing + 'P', marker.queued && marker.queued + 'Q']
      .filter(Boolean).join(' '),
  }))
  const nodes = [
    ...sources.map(source => ({
      key: source, kind: 'source', value: source, label: 'source ' + source, x: 22, y: sourceY.get(source), width: 190,
      active: !filter.source || source === filter.source, selected: source === filter.source,
    })),
    { key: 'router', kind: 'router', value: 'Tokueue', x: 340, y: middle, width: 134, active: true },
    ...rigs.map(rig => ({
      key: rig, kind: 'rig', value: rig, label: 'rig ' + rig, x: 594, y: rigY.get(rig), width: 153,
      active: !filter.rig || rig === filter.rig, selected: rig === filter.rig,
    })),
    ...models.map(({ rig, model }) => ({
      key: modelKey(rig, model), kind: 'model', value: model, rig, label: `model ${model} on ${rig}`,
      x: 840, y: modelY.get(modelKey(rig, model)), width: 198,
      active: !filter.rig || rig === filter.rig && (!filter.model || filter.model === model),
      selected: rig === filter.rig && model === filter.model,
    })),
  ]
  return { height, paths, markers, nodes }
}

export function inventoryRows(nodes, rig) {
  return (nodes ?? []).filter(node => !rig || node.nodeId === rig || node.aliases?.includes(rig)).flatMap(node =>
    (node.inventory.length ? node.inventory : [{ state: 'unknown', model: 'No models observed' }]).map(item => ({
      ...item, rig: node.nodeId, discovery: node.discovery, issue: node.issue, observed: node.lastSuccess,
      slots: item.busy == null || item.total == null ? '—' : `${item.busy} / ${item.total}`,
    })))
}

const waitReasons = {
  rig_full: 'All rig slots in use',
  model_full: 'All model slots in use',
  memory_limit: 'Memory budget or residency limit',
  rig_unavailable: 'Rig unavailable',
  model_unavailable: 'Model unavailable',
  stale_observations: 'Fleet observations stale',
  evicting: 'Model unloading',
  context_limit: 'Request exceeds token limits',
  retry_pending: 'Waiting to retry',
  awaiting_dispatch: 'Waiting for dispatch',
  awaiting_scan: 'Awaiting scheduler update',
  scheduler_stale: 'Scheduler observations stale',
  sample_limit: 'Some requests outside scheduler sample',
  preparing: 'Preparing model',
}

export function waitReason(code) {
  return waitReasons[code] ?? 'Reason unavailable'
}

export function dispatchRows(rigs, filter) {
  return (rigs ?? []).filter(item => !filter.rig || item.rig === filter.rig).flatMap(item =>
    item.models.filter(model => !filter.model || model.model === filter.model).map(model => ({
      ...model, rig: item.rig, slots: item.slots,
      reason: model.blockedReason ? waitReason(model.blockedReason)
        : model.dispatchableSlots == null ? '—'
        : model.state === 'loading' ? 'Loading' : model.state === 'cold' ? 'Requires load' : 'Ready',
    })))
}
