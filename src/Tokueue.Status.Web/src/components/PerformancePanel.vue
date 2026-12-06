<script setup>
import { computed, ref } from 'vue'
import { count, date, elapsed, percent } from '../format.js'
import { useStatusStore } from '../stores/status.js'
import PerformanceTrend from './PerformanceTrend.vue'
import PeriodSelector from './PeriodSelector.vue'

const status = useStatusStore()
const scope = ref('pairs')
const performance = computed(() => status.performance.data)
const rows = computed(() => performance.value?.rows.filter(row =>
  scope.value === 'rigs' ? row.rig && !row.model : scope.value === 'models' ? !row.rig && row.model : row.rig && row.model) ?? [])
const metrics = [
  ['queue', 'Queue'], ['firstToken', 'First token'], ['execution', 'Execution'], ['decode', 'Decode'],
  ['output', 'Output'], ['coldLoad', 'Cold loads'], ['slots', 'Slots'],
]
const durationColumns = ['queueWait', 'firstToken', 'execution']

const distribution = row => elapsed(row.p50Seconds) + ' / ' + elapsed(row.p95Seconds)
const samples = (value, coverage) => `${count(value)} samples · ${percent(coverage)}`
</script>

<template>
  <section id="performance" aria-labelledby="performance-title">
    <div class="section-title">
      <h2 id="performance-title">Fleet performance</h2>
      <div class="controls">
        <PeriodSelector id="performance-period" label="Performance period" :value="status.performancePeriod" @change="status.selectPerformancePeriod" />
        <label>Breakdown
          <select id="performance-scope" v-model="scope" aria-label="Performance breakdown">
            <option value="pairs">Models on rigs</option><option value="rigs">Rigs</option><option value="models">Models</option>
          </select>
        </label>
      </div>
    </div>
    <p class="section-note">Decode uses backend decode time per request. Aggregate uses measured execution wall-clock time, counting overlap once.</p>
    <PerformanceTrend v-if="performance || !status.performance.error" :performance="performance" />
    <div class="table-wrap panel" tabindex="0" aria-label="Fleet performance statistics">
      <table>
        <thead><tr>
          <th>Rig</th><th>Model</th><th>Attempts</th><th>Median decode tok/s</th><th>Aggregate tok/s</th>
          <th>Queue p50 / p95</th><th>First token p50 / p95</th><th>Execution p50 / p95</th><th>Cold loads p50 / p95</th><th>Slot utilization</th>
        </tr></thead>
        <tbody id="performance-rows">
          <tr v-for="row in rows" :key="JSON.stringify([row.rig, row.model])">
            <td>{{ row.rig ?? 'All' }}</td><td>{{ row.model ?? 'All' }}</td><td>{{ count(row.attempts) }}</td>
            <td>{{ count(row.decode.medianTokensPerSecond) }}<small>{{ samples(row.decode.samples, row.decode.coverage) }}</small></td>
            <td>{{ count(row.aggregate.tokensPerSecond) }}<small>{{ samples(row.aggregate.samples, row.aggregate.coverage) }} · {{ elapsed(row.aggregate.wallSeconds) }}</small></td>
            <td v-for="column in durationColumns" :key="column">
              {{ distribution(row[column]) }}<small>{{ samples(row[column].samples, row[column].coverage) }}</small>
            </td>
            <td>{{ distribution(row.coldLoad) }}<small>{{ count(row.coldLoad.count) }} loads</small></td>
            <td>{{ percent(row.slots?.utilization) }}<small v-if="row.slots">{{ samples(row.slots.knownSamples, row.slots.coverage) }}</small></td>
          </tr>
          <tr v-if="!rows.length">
            <td class="empty" colspan="10">{{ performance ? 'No model or rig measurements in this period.' : status.performance.error ? 'Performance measurements unavailable.' : 'Waiting for performance measurements' }}</td>
          </tr>
        </tbody>
      </table>
    </div>
    <p v-if="performance" id="performance-coverage" class="section-note">
      <template v-if="status.performance.error">Performance refresh unavailable · displaying the last measurement</template>
      <template v-else>Earliest measurements · {{ metrics.map(([key, label]) => {
        const at = performance.earliestCoveredAt[key]
        return label + ' ' + (at ? date(at, performance.timeZone) : '—')
      }).join(' · ') }}</template>
    </p>
  </section>
</template>
