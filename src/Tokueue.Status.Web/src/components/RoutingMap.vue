<script setup>
import { computed } from 'vue'
import { count } from '../format.js'
import { buildRoutingMap, matchesRoute, routeKey } from '../routing.js'

const props = defineProps({
  live: { type: Object, default: null },
  filter: { type: Object, required: true },
})
const emit = defineEmits(['select'])
const graph = computed(() => buildRoutingMap(props.live, props.filter))
const mobileRoutes = computed(() => props.live?.routes.filter(route => matchesRoute(route, props.filter)) ?? [])

function select(node) {
  if (node.kind !== 'router') emit('select', node)
}
</script>

<template>
  <div id="route-map" class="route-map">
    <svg v-if="graph" :viewBox="`0 0 1060 ${graph.height}`" role="group" aria-label="Routes from source through Tokueue to each rig and model">
      <text class="map-label" x="22" y="26">Sources</text>
      <text class="map-label" x="340" y="26">Router</text>
      <text class="map-label" x="594" y="26">Rigs</text>
      <text class="map-label" x="840" y="26">Models on each rig</text>
      <g v-for="path in graph.paths" :key="path.key" :class="{ dim: !path.selected }">
        <title>{{ path.label }}</title>
        <path :d="path.d" :class="['path', path.phase]" />
        <path v-if="path.selected && path.phase === 'running'" :d="path.d" class="path flow" aria-hidden="true" />
      </g>
      <text v-for="marker in graph.markers" :key="marker.key" :x="marker.x" :y="marker.y" class="route-count">{{ marker.label }}</text>
      <g v-for="node in graph.nodes" :key="node.kind + ':' + node.key"
        :transform="`translate(${node.x},${node.y - 16})`"
        class="map-node" :class="{ dim: !node.active, router: node.kind === 'router' }"
        :role="node.kind === 'router' ? undefined : 'button'" :tabindex="node.kind === 'router' ? undefined : 0"
        :aria-label="node.label" :aria-pressed="node.selected"
        @click="select(node)" @keydown.enter.prevent="select(node)" @keydown.space.prevent="select(node)">
        <title>{{ node.label ?? node.value }}</title>
        <rect :width="node.width" height="32" rx="5" />
        <text x="10" y="21">{{ node.value.length > 23 ? node.value.slice(0, 20) + '…' : node.value }}</text>
      </g>
    </svg>
    <p v-else class="empty">Waiting for routes</p>
  </div>
  <div id="mobile-routes" class="mobile-routes">
    <div v-for="route in mobileRoutes" :key="routeKey(route)" class="mobile-route">
      <div class="hops">{{ [route.source, 'Tokueue', route.rig, route.model].filter(Boolean).join(' → ') }}</div>
      <small>{{ count(route.count) }} {{ route.phase }}</small>
      <svg viewBox="0 0 320 7" preserveAspectRatio="none" aria-hidden="true">
        <path d="M 0 3 L 319 3" :class="['path', route.phase]" />
        <path v-if="route.phase === 'running'" d="M 0 3 L 319 3" class="path flow" />
      </svg>
    </div>
    <p v-if="!mobileRoutes.length" class="empty">{{ graph ? 'No active paths match this selection.' : 'Waiting for routes' }}</p>
  </div>
</template>
