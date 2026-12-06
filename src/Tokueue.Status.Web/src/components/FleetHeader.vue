<script setup>
import { computed } from 'vue'
import { useStatusStore } from '../stores/status.js'
import { count, elapsed } from '../format.js'

const status = useStatusStore()
const live = computed(() => status.live.data)
const connectionState = computed(() => status.stale ? 'stale' : live.value && status.health.data?.routerReady ? 'fresh' : '')
const connectionLabel = computed(() => status.stale
  ? live.value ? 'Stale snapshot' : 'Status unavailable'
  : status.health.data?.routerReady ? 'Router ready'
    : status.health.data || status.health.error ? 'Router unavailable' : 'Connecting')
const availability = computed(() => live.value?.fleet.availability ?? 'unknown')

function aged(seconds) {
  return seconds == null ? null : seconds + (status.snapshotAge ?? 0)
}
</script>

<template>
  <header class="masthead">
    <div class="frame masthead-content">
      <a class="brand" href="/status" aria-label="Tokueue status"><span class="mark" aria-hidden="true">T</span> Tokueue</a>
      <nav aria-label="Dashboard sections">
        <a href="#routing">Routing</a><a href="#queue">Queue</a><a href="#history">History</a><a href="#performance">Performance</a>
      </nav>
      <div id="connection" class="connection" role="status" :data-state="connectionState"><span></span><b>{{ connectionLabel }}</b></div>
    </div>
  </header>

  <div class="frame">
    <div class="title-row">
      <div>
        <h1>Fleet status</h1>
        <p id="freshness">
          <template v-if="live">
            {{ live.fleet.ageSeconds == null ? 'Fleet observation pending' : 'Fleet observed ' + elapsed(aged(live.fleet.ageSeconds)) + ' ago' }}
            · Snapshot {{ elapsed(status.snapshotAge) }} old
          </template>
          <template v-else>Waiting for the first observation</template>
        </p>
      </div>
      <div id="fleet-health" class="badge" :data-state="availability">
        Fleet {{ availability === 'unknown' ? 'availability unknown' : availability }}
      </div>
    </div>

    <dl id="headline" class="headline" aria-label="Live fleet totals">
      <div><dt>Queued</dt><dd id="total-queued">{{ count(live?.queued) }}</dd><small>Oldest waiting {{ elapsed(aged(live?.oldestQueuedSeconds)) }}</small></div>
      <div><dt>Preparing</dt><dd id="total-preparing">{{ count(live?.preparing) }}</dd><small>Included in queued</small></div>
      <div><dt>Running</dt><dd id="total-running">{{ count(live?.running) }}</dd><small>Inference in progress</small></div>
      <div><dt>Callback backlog</dt><dd id="total-callbacks">{{ count(live?.callbacks.backlog) }}</dd><small>Oldest pending {{ elapsed(aged(live?.callbacks.oldestPendingSeconds)) }}</small></div>
    </dl>
  </div>
</template>
