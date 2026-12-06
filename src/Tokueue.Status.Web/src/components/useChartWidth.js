import { onMounted, onUnmounted, ref, useTemplateRef } from 'vue'

export function useChartWidth() {
  const chart = useTemplateRef('chart')
  const width = ref(320)
  let observer

  onMounted(() => {
    width.value = Math.max(280, chart.value.clientWidth)
    observer = new ResizeObserver(([entry]) => { width.value = Math.max(280, entry.contentRect.width) })
    observer.observe(chart.value)
  })
  onUnmounted(() => observer?.disconnect())
  return width
}
