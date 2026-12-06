const api = '/api/status/v1/';
const $ = id => document.getElementById(id);
const number = new Intl.NumberFormat(undefined, { maximumFractionDigits: 1 });
const colors = ['#65dec6', '#9dacf7', '#f3bc75', '#f08caa', '#7ec8f4', '#bdd886', '#c4a4ef', '#e6ab8b'];
const elapsed = seconds => seconds == null ? '—' :
  seconds < 60 ? number.format(seconds) + ' s' :
  seconds < 3600 ? Math.floor(seconds / 60) + 'm ' + Math.floor(seconds % 60) + 's' :
  Math.floor(seconds / 3600) + 'h ' + Math.floor(seconds / 60 % 60) + 'm';
const count = value => value == null ? '—' : number.format(value);
const percent = value => value == null ? '—' : count(100 * value) + '%';
const date = (value, zone) => new Intl.DateTimeFormat(undefined, {
  timeZone: zone, month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit'
}).format(new Date(value));

function node(tag, value, className) {
  const element = document.createElement(tag);
  if (value != null) element.textContent = value;
  if (className) element.className = className;
  return element;
}

function svg(tag, attributes = {}, value) {
  const element = document.createElementNS('http://www.w3.org/2000/svg', tag);
  for (const [key, entry] of Object.entries(attributes)) element.setAttribute(key, entry);
  if (value != null) element.textContent = value;
  return element;
}

function cells(values) {
  const tr = node('tr');
  for (const value of values) {
    const td = node('td');
    td.append(value instanceof Node ? value : String(value ?? '—'));
    tr.append(td);
  }
  return tr;
}

function fillTable(id, rows, columns, empty) {
  if (!rows.length) {
    const tr = cells([empty]);
    tr.firstChild.colSpan = columns;
    tr.firstChild.className = 'empty';
    rows = [tr];
  }
  $(id).replaceChildren(...rows);
}

function options(id, all, items) {
  const control = $(id);
  const values = [new Option(all, ''), ...items.map(item => new Option(item.label, item.value))];
  if (JSON.stringify([...control.options].map(item => [item.value, item.text])) !==
      JSON.stringify(values.map(item => [item.value, item.text]))) {
    const selected = control.value;
    control.replaceChildren(...values);
    if (values.some(item => item.value === selected)) control.value = selected;
  }
}

async function get(path, parameters = {}) {
  const query = new URLSearchParams(Object.entries(parameters).filter(([, value]) => value));
  const result = await fetch(api + path + (query.size ? '?' + query : ''), {
    cache: 'no-store', signal: AbortSignal.timeout(6000)
  });
  if (!result.ok) throw new Error('Status unavailable');
  return result.json();
}

let live, health, submittedHistory, performance, liveFailure = false, lastLive = 0, mapKey;
let runningRequest = 0, queueRequest = 0;
const filter = { source: '', rig: '', model: '' };

function freshness() {
  const snapshotAge = lastLive ? (Date.now() - lastLive) / 1000 : null;
  const fleetAge = live?.fleet.ageSeconds;
  const observedAge = fleetAge == null || snapshotAge == null ? null : fleetAge + snapshotAge;
  const stale = liveFailure || (live && (!live.fleet.fresh || snapshotAge > 6));
  const connection = $('connection');
  const label = stale ? 'Stale snapshot' : live && health?.routerReady ? 'Router ready' : live ? 'Router unavailable' : 'Connecting';
  if (connection.lastElementChild.textContent !== label) connection.lastElementChild.textContent = label;
  connection.dataset.state = stale ? 'stale' : live && health?.routerReady ? 'fresh' : '';
  $('freshness').textContent = observedAge == null
    ? live ? 'Fleet observation pending · Snapshot ' + elapsed(snapshotAge) + ' old' : 'Waiting for the first observation'
    : 'Fleet observed ' + elapsed(observedAge) + ' ago · Snapshot ' + elapsed(snapshotAge) + ' old';
  const fleetLabel = $('fleet-health');
  fleetLabel.dataset.state = live?.fleet.availability ?? 'unknown';
  fleetLabel.textContent = 'Fleet ' + (live?.fleet.availability ?? 'availability unknown');
  if (live) {
    $('oldest-queue').textContent = 'Oldest waiting ' + elapsed(live.oldestQueuedSeconds == null ? null : live.oldestQueuedSeconds + snapshotAge);
    $('oldest-callback').textContent = 'Oldest pending ' + elapsed(live.callbacks.oldestPendingSeconds == null ? null : live.callbacks.oldestPendingSeconds + snapshotAge);
  }
}

function choose(next, focusBack) {
  Object.assign(filter, next);
  if (live) renderRoutes(focusBack);
  loadRunning();
}

function mapNode(drawing, x, y, width, value, target, key, active, selected) {
  const group = svg('g', { class: 'map-node' + (target ? '' : ' router') + (active ? '' : ' dim'),
    transform: `translate(${x},${y - 16})` });
  if (target) {
    group.setAttribute('role', 'button');
    group.setAttribute('tabindex', '0');
    const label = target === 'model' ? 'model ' + value + ' on ' + JSON.parse(key)[0] : target + ' ' + value;
    group.setAttribute('aria-label', label);
    group.setAttribute('aria-pressed', selected);
    const focusKey = target + ':' + key;
    group.dataset.focus = focusKey;
    const pick = () => {
      if (target === 'model') {
        const [rig, model] = JSON.parse(key);
        choose({ rig, model: filter.rig === rig && filter.model === model ? '' : model }, focusKey);
      } else {
        const next = filter[target] === value ? '' : value;
        choose(target === 'rig' ? { rig: next, model: '' } : { source: next }, focusKey);
      }
    };
    group.addEventListener('click', pick);
    group.addEventListener('keydown', event => {
      if (event.key === 'Enter' || event.key === ' ') {
        event.preventDefault();
        pick();
      }
    });
  }
  group.append(svg('title', {}, value), svg('rect', { width, height: 32, rx: 5 }),
    svg('text', { x: 10, y: 21 }, value.length > 23 ? value.slice(0, 20) + '…' : value));
  drawing.append(group);
}

function path(drawing, d, phase, selected, title) {
  const group = svg('g', { class: selected ? '' : 'dim' });
  group.append(svg('title', {}, title), svg('path', { d, class: 'path ' + phase }));
  if (selected && phase === 'running') group.append(svg('path', { d, class: 'path flow', 'aria-hidden': 'true' }));
  drawing.append(group);
}

const modelKey = (rig, model) => JSON.stringify([rig, model]);

function renderRoutes(focusBack) {
  const modelOptions = live.rigs.flatMap(rig => rig.models
    .filter(() => !filter.rig || filter.rig === rig.rig)
    .map(model => ({ value: modelKey(rig.rig, model.model), label: rig.rig + ' / ' + model.model })));
  const sourceChoices = [...new Set([...live.sources.map(item => item.source), ...(filter.source ? [filter.source] : [])])];
  options('route-source', 'All sources', sourceChoices.map(source => ({ label: source, value: source })));
  options('route-rig', 'All rigs', live.rigs.map(rig => ({ label: rig.rig, value: rig.rig })));
  options('route-model', 'All models', modelOptions);
  $('route-source').value = filter.source;
  $('route-rig').value = filter.rig;
  $('route-model').value = filter.model ? modelKey(filter.rig, filter.model) : '';
  const filtering = filter.source || filter.rig || filter.model;
  $('clear-route').disabled = !filtering;
  const matches = route => (!filter.source || route.source === filter.source) && (!filter.rig || route.rig === filter.rig) &&
    (!filter.model || route.model === filter.model);

  const rig = live.rigs.find(rig => rig.rig === filter.rig);
  const inspector = $('rig-inspector');
  inspector.hidden = !rig;
  if (rig) {
    inspector.replaceChildren(node('strong', rig.rig + ' · '), document.createTextNode(
      `Slots ${count(rig.slots.busy)} / ${count(rig.slots.capacity)} busy · ${count(rig.slots.reserved)} reserved · Observed ${elapsed(rig.observation.ageSeconds)} ago`));
    const residents = rig.models.filter(model => ['resident', 'loading', 'sleeping'].includes(model.state));
    inspector.append(node('div', residents.length ? residents.map(model => model.model + ' (' + model.state + ')').join(' · ')
      : 'No resident or loading models observed'));
  }

  const fingerprint = JSON.stringify([filter, live.routes, live.rigs.map(item => [item.rig, item.models.map(model => model.model)])]);
  if (fingerprint === mapKey) return;
  mapKey = fingerprint;
  const previous = focusBack ?? document.activeElement?.dataset.focus;
  const allModels = live.rigs.flatMap(rig => rig.models.map(model => ({ rig: rig.rig, model: model.model })));
  const height = Math.max(185, 70 + 42 * Math.max(sourceChoices.length, allModels.length, live.rigs.length));
  const y = (index, length) => 50 + (height - 82) * (index + .5) / Math.max(1, length);
  const sourceY = new Map(sourceChoices.map((source, index) => [source, y(index, sourceChoices.length)]));
  const rigY = new Map(live.rigs.map((rig, index) => [rig.rig, y(index, live.rigs.length)]));
  const modelY = new Map(allModels.map((item, index) => [modelKey(item.rig, item.model), y(index, allModels.length)]));
  const middle = y(0, 1);
  const drawing = svg('svg', { viewBox: `0 0 1060 ${height}`, role: 'group', 'aria-label': 'Routes from source through Tokueue to each rig and model' });
  for (const [x, label] of [[22, 'Sources'], [340, 'Router'], [594, 'Rigs'], [840, 'Models on each rig']]) {
    drawing.append(svg('text', { class: 'map-label', x, y: 26 }, label));
  }
  const corner = (x1, y1, x2, y2) => `C ${(x1 + x2) / 2} ${y1} ${(x1 + x2) / 2} ${y2} ${x2} ${y2}`;
  for (const item of allModels) {
    const rigAt = rigY.get(item.rig);
    const modelAt = modelY.get(modelKey(item.rig, item.model));
    if (live.routes.some(route => route.rig === item.rig && route.model === item.model)) continue;
    path(drawing, `M 474 ${middle} ${corner(474, middle, 594, rigAt)} M 747 ${rigAt} ${corner(747, rigAt, 840, modelAt)}`,
      'idle', !filtering, `${item.rig} to ${item.model}, idle`);
  }

  const ordered = [...live.routes].sort((a, b) => Number(matches(a)) - Number(matches(b)));
  ordered.forEach((route, index) => {
    const begin = sourceY.get(route.source);
    const bend = middle + (index % 9 - 4) * 3;
    let d = `M 212 ${begin} ${corner(212, begin, 340, bend)}`;
    const modelAt = modelY.get(modelKey(route.rig, route.model));
    const rigAt = rigY.get(route.rig);
    const end = modelAt ?? rigAt;
    if (end != null) {
      d += ` L 474 ${bend} ${corner(474, bend, 594, rigAt)} L 747 ${rigAt} ${corner(747, rigAt, 840, end)}`;
    }
    const label = `${route.source} → Tokueue${route.rig ? ' → ' + route.rig + ' → ' + route.model : ''}: ${route.count} ${route.phase}`;
    path(drawing, d, route.phase, matches(route), label);
  });

  // Group annotations near the destinations so overlapping assignments stay legible.
  const markers = new Map();
  for (const route of live.routes.filter(matches)) {
    const at = route.rig ? modelY.get(modelKey(route.rig, route.model)) : sourceY.get(route.source);
    if (at == null) continue;
    const key = route.rig ? modelKey(route.rig, route.model) : route.source;
    const marker = markers.get(key) ?? { x: route.rig ? 814 : 231, at, running: 0, preparing: 0, queued: 0 };
    marker[route.phase] += route.count;
    markers.set(key, marker);
  }
  for (const { x, at, running, preparing, queued } of markers.values()) {
    const result = [running ? running + 'R' : '', preparing ? preparing + 'P' : '', queued ? queued + 'Q' : ''].filter(Boolean).join(' ');
    drawing.append(svg('text', { class: 'route-count', x, y: at - 5 }, result));
  }

  for (const [source, at] of sourceY) mapNode(drawing, 22, at, 190, source, 'source', source, !filter.source || source === filter.source, source === filter.source);
  mapNode(drawing, 340, middle, 134, 'Tokueue', null, '', true, false);
  for (const [name, at] of rigY) mapNode(drawing, 594, at, 153, name, 'rig', name, !filter.rig || name === filter.rig, name === filter.rig);
  for (const { rig, model } of allModels) {
    const key = modelKey(rig, model);
    mapNode(drawing, 840, modelY.get(key), 198, model, 'model', key,
      !filter.rig || rig === filter.rig && (!filter.model || filter.model === model), rig === filter.rig && model === filter.model);
  }
  $('route-map').replaceChildren(drawing);
  if (previous != null) [...drawing.querySelectorAll('[data-focus]')].find(item => item.dataset.focus === previous)?.focus();

  const mobile = live.routes.filter(matches).map(route => {
    const item = node('div', null, 'mobile-route');
    const hops = [route.source, 'Tokueue', route.rig, route.model].filter(Boolean).join(' → ');
    const line = svg('svg', { viewBox: '0 0 320 7', preserveAspectRatio: 'none', 'aria-hidden': 'true' });
    path(line, 'M 0 3 L 319 3', route.phase, true, route.phase);
    item.append(node('div', hops, 'hops'), node('small', `${count(route.count)} ${route.phase}`), line);
    return item;
  });
  if (!mobile.length) mobile.push(node('p', 'No active paths match this selection.', 'empty'));
  $('mobile-routes').replaceChildren(...mobile);
}

function renderLive() {
  $('total-queued').textContent = count(live.queued);
  $('total-preparing').textContent = count(live.preparing);
  $('total-running').textContent = count(live.running);
  $('total-callbacks').textContent = count(live.callbacks.backlog);
  options('queue-group', 'All groups', live.modelGroups.map(value => ({ value, label: value })));
  renderRoutes();
  freshness();
}

async function loadRunning() {
  const sequence = ++runningRequest;
  try {
    const data = await get('running', { ...filter });
    if (sequence !== runningRequest) return;
    $('request-count').textContent = count(data.requests.length) + (data.truncated ? '+ requests' : data.requests.length === 1 ? ' request' : ' requests');
    fillTable('requests', data.requests.map(item => cells([
      item.source, item.latencyClass, item.mode, item.modelGroup, item.rig, item.model,
      node('span', item.phase, 'phase ' + item.phase), elapsed(item.queueWaitSeconds), elapsed(item.executionSeconds),
      count(item.estimatedInputTokens), count(item.requestedOutputLimit), elapsed(item.firstTokenSeconds),
      count(item.generatedTokens), count(item.outputTokensPerSecond)
    ])), 14, 'No active requests match this selection.');
  } catch {
    if (sequence === runningRequest) $('request-count').textContent = 'Last request list · refresh unavailable';
  }
}

const reasons = {
  no_healthy_eligible_rig: 'No healthy eligible rig', stale_observations: 'Fleet observations stale',
  insufficient_timing_data: 'Insufficient timing data', scheduler_stale: 'Scheduler observations stale',
  forecast_limit: 'Queue exceeds forecast limit', capacity_unavailable: 'Capacity unavailable within forecast horizon'
};
function withNote(text, note) {
  const value = node('span', text);
  if (note) value.append(node('small', note));
  return value;
}

async function loadQueue() {
  const sequence = ++queueRequest;
  try {
    const data = await get('queue', { modelGroup: $('queue-group').value, mode: $('queue-mode').value });
    if (sequence !== queueRequest) return;
    fillTable('queue-rows', data.classes.map(item => cells([
      item.latencyClass, count(item.depth), count(item.preparing), elapsed(item.oldestSeconds),
      withNote(elapsed(item.observedWait.medianSeconds), count(item.observedWait.samples) + ' samples'),
      elapsed(item.observedWait.p90Seconds),
      item.forecast.unavailableReason ? reasons[item.forecast.unavailableReason] : '~' + elapsed(item.forecast.seconds),
      count(item.forecast.eligibleRigCount)
    ])), 8, 'No queue measurements');
    $('queue-time').textContent = 'Forecast observed ' + date(data.observedAt) + ' · Observed waits cover the previous 24 hours';
  } catch {
    if (sequence === queueRequest) $('queue-time').textContent = 'Queue refresh unavailable · displaying the last measurement';
  }
}

async function poll() {
  try {
    const [snapshot, status] = await Promise.all([get('live'), get('health')]);
    live = snapshot;
    health = status;
    lastLive = Date.now();
    liveFailure = false;
    renderLive();
  } catch {
    liveFailure = true;
    freshness();
  }
  await Promise.all([loadRunning(), loadQueue()]);
  setTimeout(poll, 2000);
}

function renderHistory() {
  if (!submittedHistory) return;
  const data = submittedHistory;
  const source = $('history-source').value;
  const series = data.sources.filter(item => !source || source === item.source);
  const palette = new Map(data.sources.map((item, index) => [item.source, colors[index % colors.length]]));
  const total = source ? series[0]?.outcomes.volume ?? 0 : data.totals.volume;
  const volume = bucket => source ? bucket.sources.find(point => point.source === source)?.outcomes.volume ?? 0 : bucket.totals?.volume ?? 0;
  $('history-total').textContent = count(total);
  $('history-range').textContent = `${date(data.start, data.timeZone)} – ${date(data.end, data.timeZone)} · ${data.timeZone}`;
  const missing = data.buckets.filter(bucket => bucket.coverage === 'missing').length;
  const partial = data.buckets.filter(bucket => bucket.coverage === 'partial').length;
  $('history-coverage').textContent = `Complete collection since ${date(data.coverage.completeSince, data.timeZone)} · ${missing} missing and ${partial} partially covered buckets`;
  const peak = Math.max(1, ...data.buckets.map(volume));
  const chartWidth = Math.max(280, $('history-chart').clientWidth);
  const chart = svg('svg', { viewBox: `0 0 ${chartWidth} 166`, preserveAspectRatio: 'none', role: 'img',
    'aria-label': 'Stacked submission volume. Muted columns have missing or partial coverage.' });
  for (const [at, text] of [[14, count(peak)], [140, '0']]) {
    chart.append(svg('line', { x1: 38, x2: chartWidth, y1: at, y2: at }), svg('text', { x: 1, y: at + 3 }, text));
  }
  const width = (chartWidth - 38) / data.buckets.length;
  const barWidth = width < 4 ? width * .85 : width - .5;
  data.buckets.forEach((bucket, index) => {
    let base = 140;
    const x = 38 + width * index;
    const group = svg('g');
    group.append(svg('title', {}, `${date(bucket.start, data.timeZone)} to ${date(bucket.end, data.timeZone)} · ${bucket.coverage}${bucket.partial ? ', current bucket' : ''} · ${volume(bucket)} submissions`));
    group.append(svg('rect', { x, y: 14, width: barWidth, height: 126,
      fill: bucket.coverage === 'missing' ? '#344151' : bucket.coverage === 'partial' || bucket.partial ? '#222d3b' : 'transparent' }));
    for (const item of bucket.sources.filter(item => !source || item.source === source)) {
      const height = item.outcomes.volume / peak * 126;
      base -= height;
      group.append(svg('rect', { x, y: base, width: barWidth, height, fill: palette.get(item.source) }));
    }
    chart.append(group);
  });
  chart.append(svg('text', { x: 38, y: 161 }, date(data.start, data.timeZone)),
    svg('text', { x: chartWidth, y: 161, 'text-anchor': 'end' }, date(data.end, data.timeZone)));
  $('history-chart').replaceChildren(chart);
  $('history-key').replaceChildren(...data.sources.map(item => {
    const button = node('button');
    button.type = 'button';
    button.setAttribute('aria-pressed', source === item.source);
    const dot = node('i');
    dot.style.backgroundColor = palette.get(item.source);
    button.append(dot, document.createTextNode(item.source));
    button.onclick = () => { $('history-source').value = source === item.source ? '' : item.source; renderHistory(); };
    return button;
  }));
  fillTable('history-rows', series.map(item => cells([
    item.source, count(item.outcomes.volume), percent(item.share), count(item.outcomes.succeeded),
    count(item.outcomes.failed), count(item.outcomes.abandoned), count(item.outcomes.stillOpen)
  ])), 7, 'No submissions recorded in this period.');
}

const distribution = row => withNote(elapsed(row.p50Seconds) + ' / ' + elapsed(row.p95Seconds),
  `${count(row.samples)} samples · ${percent(row.coverage)}`);

function renderTrend() {
  const data = performance;
  if (!data) return;
  const key = $('trend-metric').value;
  const property = key === 'decode' ? 'medianTokensPerSecond' : key === 'queueWait' ? 'p95Seconds' : 'p50Seconds';
  const unit = key === 'decode' ? ' tok/s' : ' s';
  const points = data.trend ?? [];
  const peak = Math.max(1, ...points.map(item => item[key][property] ?? 0));
  const chartWidth = Math.max(280, $('trend-chart').clientWidth);
  const chart = svg('svg', { viewBox: `0 0 ${chartWidth} 166`, preserveAspectRatio: 'none', role: 'img',
    'aria-label': $('trend-metric').selectedOptions[0].text + ' by time. Gaps indicate missing measurements.' });
  for (const [at, text] of [[14, count(peak) + unit], [140, '0']]) {
    chart.append(svg('line', { x1: 66, x2: chartWidth, y1: at, y2: at }), svg('text', { x: 1, y: at + 3 }, text));
  }
  const width = (chartWidth - 66) / Math.max(1, points.length);
  let previous;
  let measured = false;
  points.forEach((point, index) => {
    const value = point[key][property];
    if (value == null) {
      previous = null;
      return;
    }
    measured = true;
    const x = 66 + width * (index + .5);
    const y = 140 - 126 * value / peak;
    if (previous) chart.append(svg('path', { d: `M ${previous.x} ${previous.y} L ${x} ${y}`, class: 'path running' }));
    previous = { x, y };
    const marker = svg('circle', { cx: x, cy: y, r: 3.5, fill: '#65dec6' });
    marker.append(svg('title', {}, `${date(point.start, data.timeZone)} · ${count(value)}${unit} · ${point[key].samples} samples`));
    chart.append(marker);
  });
  if (!measured) chart.append(svg('text', { x: chartWidth / 2, y: 82, 'text-anchor': 'middle' }, 'No measurements in this period'));
  chart.append(svg('text', { x: 66, y: 161 }, date(data.start, data.timeZone)),
    svg('text', { x: chartWidth, y: 161, 'text-anchor': 'end' }, date(data.end, data.timeZone)));
  $('trend-chart').replaceChildren(chart);
}

function renderPerformance() {
  if (!performance) return;
  renderTrend();
  const scope = $('performance-scope').value;
  fillTable('performance-rows', performance.rows.filter(row =>
    scope === 'rigs' ? row.rig && !row.model : scope === 'models' ? !row.rig && row.model : row.rig && row.model
  ).map(row => cells([
    row.rig ?? 'All', row.model ?? 'All', count(row.attempts),
    withNote(count(row.decode.medianTokensPerSecond), `${count(row.decode.samples)} samples · ${percent(row.decode.coverage)}`),
    withNote(count(row.aggregate.tokensPerSecond), `${count(row.aggregate.samples)} samples · ${percent(row.aggregate.coverage)} · ${elapsed(row.aggregate.wallSeconds)}`),
    distribution(row.queueWait), distribution(row.firstToken), distribution(row.execution),
    withNote(elapsed(row.coldLoad.p50Seconds) + ' / ' + elapsed(row.coldLoad.p95Seconds), count(row.coldLoad.count) + ' loads'),
    row.slots ? withNote(percent(row.slots.utilization), `${count(row.slots.knownSamples)} samples · ${percent(row.slots.coverage)}`) : '—'
  ])), 10, 'No model or rig measurements in this period.');
  const metrics = [['queue', 'Queue'], ['firstToken', 'First token'], ['execution', 'Execution'],
    ['decode', 'Decode'], ['output', 'Output'], ['coldLoad', 'Cold loads'], ['slots', 'Slots']];
  $('performance-coverage').textContent = 'Earliest measurements · ' + metrics.map(([key, label]) => {
    const at = performance.earliestCoveredAt[key];
    return label + ' ' + (at ? date(at, performance.timeZone) : '—');
  }).join(' · ');
}

const refreshTimers = {};
const revisions = {};
async function loadPeriod(endpoint, control, accept, onFailure) {
  clearTimeout(refreshTimers[endpoint]);
  const sequence = (revisions[endpoint] ?? 0) + 1;
  revisions[endpoint] = sequence;
  let delay = 10000;
  try {
    const data = await get(endpoint, { period: $(control).value });
    if (revisions[endpoint] !== sequence) return;
    accept(data);
    delay = Math.max(250, (Date.parse(data.nextRefreshAt) - Date.parse(data.observedAt)) + 100);
  } catch {
    if (revisions[endpoint] !== sequence) return;
    onFailure();
  }
  refreshTimers[endpoint] = setTimeout(() => loadPeriod(endpoint, control, accept, onFailure), delay);
}

const loadHistory = () => loadPeriod('history', 'history-period', data => {
  submittedHistory = data;
  options('history-source', 'All sources', data.sources.map(item => ({ label: item.source, value: item.source })));
  renderHistory();
}, () => { $('history-coverage').textContent = 'History refresh unavailable'; });

const loadPerformance = () => loadPeriod('models', 'performance-period', data => {
  performance = data;
  renderPerformance();
}, () => { $('performance-coverage').textContent = 'Performance refresh unavailable'; });

$('route-source').onchange = event => choose({ source: event.target.value });
$('route-rig').onchange = event => choose({ rig: event.target.value, model: '' });
$('route-model').onchange = event => {
  if (!event.target.value) choose({ model: '' });
  else {
    const [rig, model] = JSON.parse(event.target.value);
    choose({ rig, model });
  }
};
$('clear-route').onclick = () => choose({ source: '', rig: '', model: '' });
$('queue-group').onchange = loadQueue;
$('queue-mode').onchange = loadQueue;
$('history-period').onchange = loadHistory;
$('history-source').onchange = renderHistory;
$('performance-period').onchange = loadPerformance;
$('performance-scope').onchange = renderPerformance;
$('trend-metric').onchange = renderTrend;

let resizeTimer;
window.addEventListener('resize', () => {
  clearTimeout(resizeTimer);
  resizeTimer = setTimeout(() => { renderHistory(); renderTrend(); }, 100);
});
setInterval(freshness, 1000);
poll();
loadHistory();
loadPerformance();
