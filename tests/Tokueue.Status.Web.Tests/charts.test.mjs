import assert from 'node:assert/strict'
import { test } from 'node:test'
import { historyPlot, trendPlot } from '../../src/Tokueue.Status.Web/src/charts.js'

const bucket = (sources, coverage = 'complete', partial = false) => ({
  coverage, partial, totals: { volume: sources.reduce((sum, item) => sum + item.outcomes.volume, 0) }, sources,
})
const point = (source, volume) => ({ source, outcomes: { volume } })

test('stacked volume reconciles with the cohort and preserves missing coverage when selecting a source', () => {
  const buckets = [bucket([point('studio', 2), point('worker', 3)]), bucket([], 'missing'), bucket([point('worker', 1)], 'complete', true)]
  const all = historyPlot(buckets, '', 900)
  assert.equal(all.peak, 5)
  assert.equal(all.bars[0].segments.reduce((sum, segment) => sum + segment.height, 0), 126)
  assert.equal(all.bars[1].coverage, 'missing')
  const studio = historyPlot(buckets, 'studio', 360)
  assert.equal(studio.peak, 2)
  assert.deepEqual(studio.bars.map(bar => bar.volume), [2, 0, 0])
  assert.equal(studio.bars[2].partial, true)
})

test('trend draws gaps for missing samples and includes a measured zero', () => {
  const points = [0, 1, null, 2, 4].map(p95Seconds => ({ queueWait: { p95Seconds, samples: p95Seconds == null ? 0 : 1 } }))
  const plot = trendPlot(points, 'queueWait', 'p95Seconds', 390)
  assert.equal(plot.peak, 4)
  assert.equal(plot.points.length, 4)
  assert.equal(plot.points[0].value, 0)
  assert.deepEqual(plot.segments.map(item => item.index), [1, 4])
  assert.deepEqual(trendPlot([], 'decode', 'medianTokensPerSecond', 390).points, [])
})

test('abandoned volume scales independently and respects the selected source', () => {
  const sources = ['a', 'b'].map((source, i) => ({ source, outcomes: { volume: 8, abandoned: i + 1 } }))
  const buckets = [{ totals: { volume: 16, abandoned: 3 }, sources }]
  assert.equal(historyPlot(buckets, '', 400, 'abandoned').peak, 3)
  const plot = historyPlot(buckets, 'b', 400, 'abandoned')
  assert.equal(plot.peak, 2)
  assert.equal(plot.bars[0].segments[0].height, 126)
})

test('drop tooltip data follows the selected source and leaves missing buckets blank', () => {
  const sources = [{ source: 'app', outcomes: { volume: 2, drops: { totalSeconds: 4 } } }]
  const buckets = [{ totals: { volume: 3, drops: { totalSeconds: 7 } }, sources }, bucket([], 'missing')]
  assert.equal(historyPlot(buckets, '', 400).bars[0].drops.totalSeconds, 7)
  const plot = historyPlot(buckets, 'app', 400)
  assert.equal(plot.bars[0].drops.totalSeconds, 4)
  assert.equal(plot.bars[1].drops, undefined)
})
