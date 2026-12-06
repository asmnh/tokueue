<script setup>
import { computed, ref } from 'vue'
import { trendPlot } from '../charts.js'
import { count, date } from '../format.js'
import { useChartWidth } from './useChartWidth.js'

const props = defineProps({ performance: { type: Object, default: null } })
const metrics = {
  queueWait: { label: 'Queue p95', field: 'p95Seconds', unit: ' s' },
  execution: { label: 'Execution p50', field: 'p50Seconds', unit: ' s' },
  decode: { label: 'Median decode', field: 'medianTokensPerSecond', unit: ' tok/s' },
}
const metric = ref('queueWait')
const descriptor = computed(() => metrics[metric.value])
const width = useChartWidth()
const plot = computed(() => trendPlot(props.performance?.trend ?? [], metric.value, descriptor.value.field, width.value))
</script>

<template>
  <div id="performance-trend" class="panel chart-panel">
    <div class="chart-heading">
      <h3>Fleet trend</h3>
      <label>Metric
        <select id="trend-metric" v-model="metric" aria-label="Performance trend metric">
          <option v-for="(item, key) in metrics" :key="key" :value="key">{{ item.label }}</option>
        </select>
      </label>
    </div>
    <div id="trend-chart" ref="chart" class="chart">
      <svg v-if="performance" :viewBox="`0 0 ${width} 166`" preserveAspectRatio="none" role="img"
        :aria-label="descriptor.label + ' by time. Gaps indicate missing measurements.'">
        <line x1="66" :x2="width" y1="14" y2="14" /><text x="1" y="17">{{ count(plot.peak) }}{{ descriptor.unit }}</text>
        <line x1="66" :x2="width" y1="140" y2="140" /><text x="1" y="143">0</text>
        <path v-for="segment in plot.segments" :key="segment.index" :d="segment.d" class="path running" />
        <circle v-for="point in plot.points" :key="point.index" :cx="point.x" :cy="point.y" r="3.5" fill="#65dec6">
          <title>{{ date(point.start, performance.timeZone) }} · {{ count(point.value) }}{{ descriptor.unit }} · {{ point.samples }} samples</title>
        </circle>
        <text v-if="!plot.points.length" :x="width / 2" y="82" text-anchor="middle">No measurements in this period</text>
        <text x="66" y="161">{{ date(performance.start, performance.timeZone) }}</text>
        <text :x="width" y="161" text-anchor="end">{{ date(performance.end, performance.timeZone) }}</text>
      </svg>
      <p v-else class="empty">Waiting for trend measurements</p>
    </div>
  </div>
</template>
