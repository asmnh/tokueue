<script setup>
import { onMounted, onUnmounted } from 'vue'
import { useStatusStore } from './stores/status.js'
import FleetHeader from './components/FleetHeader.vue'
import LiveRouting from './components/LiveRouting.vue'
import QueuePanel from './components/QueuePanel.vue'
import HistoryPanel from './components/HistoryPanel.vue'
import PerformancePanel from './components/PerformancePanel.vue'

const status = useStatusStore()
onMounted(status.start)
onUnmounted(status.stop)
</script>

<template>
  <FleetHeader />
  <main class="frame">
    <LiveRouting />
    <QueuePanel />
    <HistoryPanel />
    <PerformancePanel />
  </main>
  <footer class="frame">
    <span>Tokueue</span><a href="/api/status/v1/health">Status API</a>
  </footer>
</template>
