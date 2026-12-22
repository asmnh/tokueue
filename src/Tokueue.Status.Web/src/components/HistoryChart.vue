<script setup>
import { computed } from 'vue'
import { historyPlot } from '../charts.js'
import { count, date, elapsed } from '../format.js'
import { useChartWidth } from './useChartWidth.js'

const props = defineProps({
  history: { type: Object, required: true },
  source: { type: String, default: '' },
  metric: { type: String, default: 'volume' },
  palette: { type: Map, required: true },
})
const width = useChartWidth()
const plot = computed(() => historyPlot(props.history.buckets, props.source, width.value, props.metric))

function dropDetails(drops) {
  if (!drops) return ''
  return ` · Abandoned averages · Input ${count(drops.inputBytes)} bytes · Time to drop ${elapsed(drops.totalSeconds)}`
    + ` · Queue ${elapsed(drops.queueSeconds)} · Processing ${elapsed(drops.executionSeconds)} · TTFT ${elapsed(drops.firstTokenSeconds)}`
}

function color(bar) {
  if (bar.coverage === 'missing') return '#344151'
  return bar.coverage === 'partial' || bar.partial ? '#222d3b' : 'transparent'
}
</script>

<template>
  <div id="history-chart" ref="chart" class="chart">
    <svg :viewBox="`0 0 ${width} 166`" preserveAspectRatio="none" role="img"
      :aria-label="metric === 'volume' ? 'Submission volume by source' : 'Abandoned requests by source'">
      <line x1="38" :x2="width" y1="14" y2="14" /><text x="1" y="17">{{ count(plot.peak) }}</text>
      <line x1="38" :x2="width" y1="140" y2="140" /><text x="1" y="143">0</text>
      <g v-for="bar in plot.bars" :key="bar.start">
        <title>{{ date(bar.start, history.timeZone) }} to {{ date(bar.end, history.timeZone) }} · {{ bar.coverage }}{{ bar.partial ? ', current bucket' : '' }} · {{ bar.volume }} {{ metric === 'volume' ? 'submissions' : 'abandoned' }}{{ dropDetails(bar.drops) }}</title>
        <rect :x="bar.x" y="14" :width="bar.width" height="126" :fill="color(bar)" />
        <rect v-for="item in bar.segments" :key="item.source" :x="bar.x" :y="item.y" :width="bar.width" :height="item.height" :fill="palette.get(item.source)" />
      </g>
      <text x="38" y="161">{{ date(history.start, history.timeZone) }}</text>
      <text :x="width" y="161" text-anchor="end">{{ date(history.end, history.timeZone) }}</text>
    </svg>
  </div>
</template>
