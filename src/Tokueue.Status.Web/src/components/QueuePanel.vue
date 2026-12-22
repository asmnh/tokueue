<script setup>
import { computed } from 'vue'
import { count, date, elapsed } from '../format.js'
import { waitReason } from '../routing.js'
import { useStatusStore } from '../stores/status.js'

const status = useStatusStore()
const queue = computed(() => status.queue.data)
const groups = computed(() => status.live.data?.modelGroups ?? [])
const reasons = {
  no_healthy_eligible_rig: 'No healthy eligible rig',
  stale_observations: 'Fleet observations stale',
  insufficient_timing_data: 'Insufficient timing data',
  scheduler_stale: 'Scheduler observations stale',
  forecast_limit: 'Queue exceeds forecast limit',
  capacity_unavailable: 'Capacity unavailable within forecast horizon',
}

function estimate(forecast) {
  return forecast.unavailableReason ? reasons[forecast.unavailableReason] ?? 'Estimate unavailable' : '~' + elapsed(forecast.seconds)
}
</script>

<template>
  <section id="queue" aria-labelledby="queue-title">
    <div class="section-title">
      <h2 id="queue-title">Queue &amp; wait</h2>
      <div class="controls">
        <label>Model group
          <select id="queue-group" aria-label="Queue model group" :value="status.queueFilters.modelGroup" @change="status.selectQueue({ modelGroup: $event.target.value })">
            <option value="">All groups</option><option v-for="group in groups" :key="group" :value="group">{{ group }}</option>
          </select>
        </label>
        <label>Mode
          <select id="queue-mode" aria-label="Queue submission mode" :value="status.queueFilters.mode" @change="status.selectQueue({ mode: $event.target.value })">
            <option value="">All modes</option><option value="sync">Sync</option><option value="async">Async</option>
          </select>
        </label>
      </div>
    </div>
    <p class="section-note">Wait runs from admission to inference dispatch, including model preparation.</p>
    <div class="table-wrap panel" tabindex="0" aria-label="Queue wait table">
      <table>
        <thead><tr><th>Latency class</th><th>Depth</th><th>Preparing</th><th>Why waiting</th><th>Oldest</th><th>Recent p50</th><th>Recent p90</th><th>New arrival</th><th>Eligible rigs</th></tr></thead>
        <tbody id="queue-rows">
          <tr v-for="item in queue?.classes" :key="item.latencyClass">
            <td>{{ item.latencyClass }}</td><td>{{ count(item.depth) }}</td><td>{{ count(item.preparing) }}</td>
            <td>
              <template v-if="item.waitReasons?.length">
                <div v-for="reason in item.waitReasons" :key="reason">{{ waitReason(reason) }}</div>
              </template>
              <template v-else>—</template>
            </td>
            <td>{{ elapsed(item.oldestSeconds) }}</td>
            <td>{{ elapsed(item.observedWait.medianSeconds) }}<small>{{ count(item.observedWait.samples) }} samples</small></td>
            <td>{{ elapsed(item.observedWait.p90Seconds) }}</td><td>{{ estimate(item.forecast) }}</td><td>{{ count(item.forecast.eligibleRigCount) }}</td>
          </tr>
          <tr v-if="!queue?.classes.length"><td class="empty" colspan="9">{{ status.queue.error ? 'Queue measurements unavailable.' : 'Waiting for queue measurements' }}</td></tr>
        </tbody>
      </table>
    </div>
    <p v-if="queue" id="queue-time" class="section-note">
      <template v-if="status.queue.error">Queue refresh unavailable · displaying the last measurement</template>
      <template v-else>Forecast observed {{ date(queue.observedAt) }} · Observed waits cover the previous 24 hours</template>
    </p>
  </section>
</template>
