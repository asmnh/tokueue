const plotHeight = 126
const plotBottom = 140

export function historyPlot(buckets, source, chartWidth, metric = 'volume') {
  const values = buckets.map(bucket => {
    const points = source ? bucket.sources.filter(item => item.source === source) : bucket.sources
    const outcomes = source ? points[0]?.outcomes : bucket.totals
    return { ...bucket, points, volume: outcomes?.[metric] ?? 0, drops: outcomes?.drops }
  })
  const peak = values.reduce((high, bucket) => Math.max(high, bucket.volume), 1)
  const slot = (chartWidth - 38) / Math.max(1, values.length)
  const width = slot < 4 ? slot * 0.85 : slot - 0.5
  const bars = values.map((bucket, index) => {
    let y = plotBottom
    const segments = bucket.points.map(item => {
      const height = item.outcomes[metric] / peak * plotHeight
      y -= height
      return { source: item.source, height, y }
    })
    return { ...bucket, x: 38 + slot * index, width, segments }
  })
  return { peak, bars }
}

export function trendPlot(buckets, key, field, chartWidth) {
  const peak = buckets.reduce((high, bucket) => Math.max(high, bucket[key][field] ?? 0), 1)
  const slot = (chartWidth - 66) / Math.max(1, buckets.length)
  const points = []
  const segments = []
  let previous
  buckets.forEach((bucket, index) => {
    const value = bucket[key][field]
    if (value == null) {
      previous = undefined
      return
    }
    const point = {
      index, start: bucket.start, value, samples: bucket[key].samples,
      x: 66 + slot * (index + 0.5), y: plotBottom - plotHeight * value / peak,
    }
    if (previous) segments.push({ index, d: `M ${previous.x} ${previous.y} L ${point.x} ${point.y}` })
    points.push(point)
    previous = point
  })
  return { peak, points, segments }
}
