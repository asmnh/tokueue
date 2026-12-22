<script setup>
import { computed } from 'vue'
import { useStatusStore } from '../stores/status.js'
import { count, elapsed } from '../format.js'
import { modelKey, sourceLabels, inventoryRows, dispatchRows } from '../routing.js'
import RoutingMap from './RoutingMap.vue'

const status = useStatusStore()
const live = computed(() => status.live.data)
const routes = computed(() => status.route)
const sources = computed(() => sourceLabels(live.value, routes.value.source))
const rig = computed(() => live.value?.rigs.find(item => item.rig === routes.value.rig))
const residents = computed(() => rig.value?.models.filter(model => ['resident', 'loading', 'sleeping'].includes(model.state)) ?? [])
const modelOptions = computed(() => (live.value?.rigs ?? [])
  .filter(item => !routes.value.rig || item.rig === routes.value.rig)
  .flatMap(item => item.models.map(model => ({
    value: modelKey(item.rig, model.model),
    label: item.rig + ' / ' + model.model,
  }))))
const capacity = computed(() => dispatchRows(live.value?.rigs, routes.value))
const inventory = computed(() => inventoryRows(live.value?.inventory, routes.value.rig))
const requests = computed(() => status.running.data?.requests ?? [])
const filtered = computed(() => routes.value.source || routes.value.rig || routes.value.model)

function chooseModel(value) {
  if (!value) {
    status.selectRoute({ model: '' })
    return
  }
  const [rigId, model] = JSON.parse(value)
  status.selectRoute({ rig: rigId, model })
}

function chooseNode(node) {
  if (node.kind === 'model') {
    status.selectRoute({ rig: node.rig, model: node.selected ? '' : node.value })
  } else {
    status.selectRoute({ [node.kind]: node.selected ? '' : node.value, ...(node.kind === 'rig' && { model: '' }) })
  }
}
</script>

<template>
  <section id="routing" aria-labelledby="routing-title">
    <div class="section-title">
      <h2 id="routing-title">Live routing</h2>
      <ul class="legend">
        <li><i class="swatch running"></i>Running</li><li><i class="swatch preparing"></i>Preparing</li>
        <li><i class="swatch queued"></i>Queued</li><li><i class="swatch idle"></i>Idle</li>
      </ul>
    </div>
    <div class="panel map-panel">
      <div class="map-filters">
        <label>Source
          <select id="route-source" aria-label="Source app" :value="routes.source" @change="status.selectRoute({ source: $event.target.value })">
            <option value="">All sources</option><option v-for="source in sources" :key="source" :value="source">{{ source }}</option>
          </select>
        </label>
        <label>Rig
          <select id="route-rig" aria-label="Route rig" :value="routes.rig" @change="status.selectRoute({ rig: $event.target.value, model: '' })">
            <option value="">All rigs</option><option v-for="item in live?.rigs" :key="item.rig" :value="item.rig">{{ item.rig }}</option>
          </select>
        </label>
        <label>Model
          <select id="route-model" aria-label="Model on rig" :value="routes.model ? modelKey(routes.rig, routes.model) : ''" @change="chooseModel($event.target.value)">
            <option value="">All models</option><option v-for="item in modelOptions" :key="item.value" :value="item.value">{{ item.label }}</option>
          </select>
        </label>
        <button id="clear-route" type="button" class="quiet" :disabled="!filtered" @click="status.clearRoute()">Clear selection</button>
      </div>
      <RoutingMap :live="live" :filter="routes" @select="chooseNode" />
      <div v-if="rig" id="rig-inspector" class="rig-inspector">
        <strong>{{ rig.rig }} · </strong>Slots {{ count(rig.slots.busy) }} / {{ count(rig.slots.capacity) }} busy
        · {{ count(rig.slots.reserved) }} reserved · Observed {{ elapsed(rig.observation.ageSeconds) }} ago
        <div>{{ residents.length ? residents.map(model => `${model.model} (${model.state})`).join(' · ') : 'No resident or loading models observed' }}</div>
      </div>
    </div>
    <template v-if="capacity.length">
      <div class="subheading">
        <h3>Dispatch capacity</h3>
        <span>Models share rig slots. Busy slots and reservations can overlap.</span>
      </div>
      <div class="table-wrap panel inventory" tabindex="0" aria-label="Dispatch capacity">
        <table>
          <thead><tr>
            <th>Rig</th><th>Model</th><th>Can accept</th><th>Dispatch status</th>
            <th>Rig busy / total</th><th>Visible reservations</th>
          </tr></thead>
          <tbody>
            <tr v-for="row in capacity" :key="modelKey(row.rig, row.model)">
              <td>{{ row.rig }}</td><td class="inventory-id">{{ row.model }}</td>
              <td><strong>{{ count(row.dispatchableSlots) }}</strong></td><td>{{ row.reason }}</td>
              <td>{{ count(row.slots.busy) }} / {{ count(row.slots.capacity) }}</td>
              <td>{{ count(row.slots.reserved) }}</td>
            </tr>
          </tbody>
        </table>
      </div>
    </template>
    <template v-if="live?.modelLimits?.length">
      <div class="subheading">
        <h3>Model limits</h3>
        <span>Tokens per request across eligible routes. A dash means unknown.</span>
      </div>
      <div class="table-wrap panel inventory" tabindex="0" aria-label="Model limits">
        <table>
          <thead><tr><th>Model group</th><th>Total context</th><th>Max input</th><th>Max output</th></tr></thead>
          <tbody>
            <tr v-for="item in live.modelLimits" :key="item.modelGroup">
              <td class="inventory-id">{{ item.modelGroup }}</td><td>{{ count(item.contextLength) }}</td>
              <td>{{ count(item.maxInputTokens) }}</td><td>{{ count(item.maxOutputTokens) }}</td>
            </tr>
          </tbody>
        </table>
      </div>
    </template>
    <template v-if="live?.inventory">
      <div class="subheading">
        <h3>Model inventory</h3>
        <span>Catalog {{ live.catalogVersion }} · Memory in MiB · Slots busy / total</span>
      </div>
      <div class="table-wrap panel inventory" tabindex="0" aria-label="Model inventory">
        <table>
          <thead><tr>
            <th>Rig / discovery</th><th>Model / backend</th><th>Origin</th><th>State / reason</th>
            <th>Quantization</th><th>Context</th><th>Estimate</th><th>Measured</th><th>Slots</th><th>Last success</th>
          </tr></thead>
          <tbody>
            <tr v-for="(row, index) in inventory" :key="index">
              <td>{{ row.rig }}<small>{{ row.discovery }}</small><small>{{ row.issue }}</small></td>
              <td class="inventory-id">{{ row.model ?? row.backend ?? 'Withheld' }}<small v-if="row.model">{{ row.backend }}</small></td>
              <td>{{ row.origin }}</td>
              <td><span class="phase" :class="{ running: row.state === 'busy', preparing: row.state === 'loading' }">{{ row.state }}</span>
                <small>{{ row.reason }}</small></td>
              <td>{{ row.quantization ?? '—' }}</td><td>{{ count(row.context) }}</td>
              <td>{{ count(row.estimatedMiB) }}</td><td>{{ count(row.measuredMiB) }}</td><td>{{ row.slots }}</td>
              <td>{{ row.observed ? new Date(row.observed).toLocaleString() : '—' }}</td>
            </tr>
            <tr v-if="!inventory.length"><td class="empty" colspan="10">No matching rigs</td></tr>
          </tbody>
        </table>
      </div>
    </template>
    <div class="subheading">
      <h3>Requests</h3>
      <div class="controls request-options">
        <label><input type="checkbox" :checked="routes.queued" @change="status.selectRoute({ queued: $event.target.checked })"> Include queued</label>
        <label><input type="checkbox" :checked="routes.past" @change="status.selectRoute({ past: $event.target.checked })"> Include past</label>
      </div>
      <span id="request-count">
        <template v-if="status.running.error && status.running.data">Last request list · refresh unavailable</template>
        <template v-else-if="status.running.data">{{ count(requests.length) }}{{ status.running.data.truncated ? '+ requests' : requests.length === 1 ? ' request' : ' requests' }}</template>
      </span>
    </div>
    <div class="table-wrap panel" tabindex="0" aria-label="Requests table">
      <table class="requests">
        <thead><tr>
          <th>Source</th><th>Latency</th><th>Mode</th><th>Requested group</th><th>Rig</th><th>Model</th><th>Phase</th>
          <th>Total</th><th>Queue wait</th><th>Execution</th><th>Input bytes</th><th>Input est.</th><th>Output limit</th><th>First token</th><th>Generated</th><th>Decode tok/s</th>
        </tr></thead>
        <tbody id="requests">
          <tr v-for="(item, index) in requests" :key="index">
            <td>{{ item.source }}</td><td>{{ item.latencyClass }}</td><td>{{ item.mode }}</td><td>{{ item.modelGroup }}</td>
            <td>{{ item.rig ?? '—' }}</td><td>{{ item.model ?? '—' }}</td><td><span :class="['phase', item.phase]">{{ item.phase }}</span></td>
            <td>{{ elapsed(item.totalSeconds) }}</td><td>{{ elapsed(item.queueWaitSeconds) }}</td><td>{{ elapsed(item.executionSeconds) }}</td><td>{{ count(item.inputBytes) }}</td><td>{{ count(item.estimatedInputTokens) }}</td>
            <td>{{ count(item.requestedOutputLimit) }}</td><td>{{ elapsed(item.firstTokenSeconds) }}</td>
            <td>{{ count(item.generatedTokens) }}</td><td>{{ count(item.outputTokensPerSecond) }}</td>
          </tr>
          <tr v-if="!requests.length">
            <td class="empty" colspan="16">
              {{ status.running.error && !status.running.data ? 'Request list unavailable.' : status.running.data ? 'No requests match this selection.' : 'Waiting for requests' }}
            </td>
          </tr>
        </tbody>
      </table>
    </div>
  </section>
</template>
