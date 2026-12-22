<script setup>
import { computed, ref } from 'vue'
import { count, date, elapsed, percent } from '../format.js'
import { useStatusStore } from '../stores/status.js'
import HistoryChart from './HistoryChart.vue'
import PeriodSelector from './PeriodSelector.vue'

const status = useStatusStore()
const history = computed(() => status.history.data)
const sources = computed(() => history.value?.sources ?? [])
const series = computed(() => sources.value.filter(item => !status.historySource || item.source === status.historySource))
const colors = ['#65dec6', '#9dacf7', '#f3bc75', '#f08caa', '#7ec8f4', '#bdd886', '#c4a4ef', '#e6ab8b']
const palette = computed(() => new Map(sources.value.map((item, index) => [item.source, colors[index % colors.length]])))
const metric = ref('volume')
const cohort = computed(() => status.historySource ? series.value[0]?.outcomes : history.value?.totals)
const total = computed(() => cohort.value?.[metric.value])
const drops = computed(() => cohort.value?.drops)
const missing = computed(() => history.value?.buckets.filter(bucket => bucket.coverage === 'missing').length)
const partial = computed(() => history.value?.buckets.filter(bucket => bucket.coverage === 'partial').length)
</script>

<template>
  <section id="history" aria-labelledby="history-title">
    <div class="section-title">
      <h2 id="history-title">Submission history</h2>
      <div class="controls">
        <label>Show
          <select v-model="metric" aria-label="History metric">
            <option value="volume">All submissions</option>
            <option value="abandoned">Abandoned</option>
          </select>
        </label>
        <PeriodSelector id="history-period" label="Submission history period" :value="status.historyPeriod" @change="status.selectHistoryPeriod" />
        <label>Source
          <select id="history-source" v-model="status.historySource" aria-label="History source">
            <option value="">All sources</option><option v-for="item in sources" :key="item.source" :value="item.source">{{ item.source }}</option>
          </select>
        </label>
      </div>
    </div>
    <div class="panel chart-panel">
      <div class="chart-heading">
        <div><strong id="history-total">{{ count(total) }}</strong><span> {{ metric === 'volume' ? 'submissions' : 'abandoned' }}</span></div>
        <p v-if="history" id="history-range">{{ date(history.start, history.timeZone) }} – {{ date(history.end, history.timeZone) }} · {{ history.timeZone }}</p>
      </div>
      <HistoryChart v-if="history" :history="history" :metric="metric" :source="status.historySource" :palette="palette" />
      <p v-else class="empty">{{ status.history.error ? 'Submission history unavailable.' : 'Waiting for submission history' }}</p>
      <div v-if="history" id="history-key" class="series-key">
        <button v-for="item in sources" :key="item.source" type="button" :aria-pressed="status.historySource === item.source"
          @click="status.historySource = status.historySource === item.source ? '' : item.source">
          <i :style="{ backgroundColor: palette.get(item.source) }"></i>{{ item.source }}
        </button>
      </div>
      <p v-if="drops" class="section-note">
        {{ count(cohort.abandoned) }} abandoned · Averages from observed values · Input {{ count(drops.inputBytes) }} bytes
        · Time to drop {{ elapsed(drops.totalSeconds) }} · Queue {{ elapsed(drops.queueSeconds) }}
        · Processing {{ elapsed(drops.executionSeconds) }} ({{ count(drops.processingSamples) }})
        · TTFT {{ elapsed(drops.firstTokenSeconds) }} ({{ count(drops.firstTokenSamples) }})
      </p>
      <p v-if="history" id="history-coverage" class="section-note">
        <template v-if="status.history.error">History refresh unavailable · displaying the last measurement</template>
        <template v-else>Complete collection since {{ date(history.coverage.completeSince, history.timeZone) }} · {{ missing }} missing and {{ partial }} partially covered buckets</template>
      </p>
    </div>
    <div class="subheading"><h3>Admission cohorts</h3></div>
    <div class="table-wrap panel" tabindex="0" aria-label="Admission outcomes by source">
      <table>
        <thead><tr><th>Source</th><th>Volume</th><th>Share</th><th>Succeeded</th><th>Failed</th><th>Abandoned</th><th>Still open</th></tr></thead>
        <tbody id="history-rows">
          <tr v-for="item in series" :key="item.source">
            <td>{{ item.source }}</td><td>{{ count(item.outcomes.volume) }}</td><td>{{ percent(item.share) }}</td>
            <td>{{ count(item.outcomes.succeeded) }}</td><td>{{ count(item.outcomes.failed) }}</td>
            <td>{{ count(item.outcomes.abandoned) }}</td><td>{{ count(item.outcomes.stillOpen) }}</td>
          </tr>
          <tr v-if="!series.length"><td class="empty" colspan="7">{{ history ? 'No submissions recorded in this period.' : status.history.error ? 'Cohorts unavailable.' : 'Waiting for cohorts' }}</td></tr>
        </tbody>
      </table>
    </div>
  </section>
</template>
