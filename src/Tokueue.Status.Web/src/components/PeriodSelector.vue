<script setup>
defineProps({
  id: { type: String, required: true },
  label: { type: String, required: true },
  value: { type: String, required: true },
})
defineEmits(['change'])
</script>

<template>
  <label>Period
    <select :id="id" :aria-label="label" :value="value" @change="$emit('change', $event.target.value)">
      <option value="last24Hours">Last 24 hours</option>
      <option value="today">Today</option>
      <option value="week">Current week</option>
      <option value="month">Current month</option>
      <option value="allTime">All time</option>
    </select>
  </label>
</template>
