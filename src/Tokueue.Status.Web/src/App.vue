<script setup>
import { onMounted, onUnmounted, ref } from 'vue'
import { useStatusStore } from './stores/status.js'
import { dashboard, setAccessToken } from './statusApi.js'
import { connect, currentUser } from './oidc.js'
import FleetHeader from './components/FleetHeader.vue'
import LiveRouting from './components/LiveRouting.vue'
import QueuePanel from './components/QueuePanel.vue'
import HistoryPanel from './components/HistoryPanel.vue'
import PerformancePanel from './components/PerformancePanel.vue'
import Accounts from './components/Accounts.vue'

const status = useStatusStore()
const me = ref(null)
const managing = ref(false)
const ready = ref(false)
const message = ref('Checking sign-in…')
let manager

function expired() {
  status.stop()
  me.value = null
  setAccessToken(null)
  message.value = 'Your session expired. Sign in again to continue.'
}

async function signIn() {
  try {
    await manager.signinRedirect()
  } catch {
    message.value = 'Could not reach Zitadel. Try again.'
  }
}

async function signOut() {
  expired()
  message.value = 'Signed out.'
  try {
    await manager.signoutRedirect()
  } catch {
    await manager.removeUser()
    message.value = 'Signed out locally. Your Zitadel session may still be active.'
  }
}

onMounted(async () => {
  try {
    manager = await connect()
    if (manager) {
      ready.value = true
      const user = await currentUser(manager)
      if (!user || user.expired) {
        message.value = 'Sign in to view your requests and API keys.'
        return
      }
      manager.events.addAccessTokenExpired(expired)
      setAccessToken(user.access_token, expired)
    }
    me.value = await dashboard('me')
    managing.value = !me.value.globalAdmin && !me.value.keyIds.length
    if (!managing.value) status.start()
  } catch {
    if (manager === null) {
      message.value = 'Dashboard unavailable. Reload to try again.'
      return
    }
    message.value = ready.value ? 'Could not verify your account. Sign in again.' : 'Dashboard sign-in is unavailable. Check the OIDC configuration.'
  }
})
onUnmounted(status.stop)
</script>

<template>
  <main v-if="!me" class="frame panel login">
    <div class="brand"><span class="mark">T</span> Tokueue</div>
    <h1>Fleet dashboard</h1>
    <p role="status">{{ message }}</p>
    <button v-if="ready" class="action primary" @click="signIn">Sign in with Zitadel</button>
  </main>
  <template v-else>
    <div class="frame account-bar">
      <span>{{ me.globalAdmin ? 'Global admin' : 'Account' }} · {{ me.subject }}</span>
      <button v-if="me.globalAdmin || me.keyIds.length" class="action" @click="managing = !managing">
        {{ managing ? 'Fleet status' : !ready ? 'API keys' : me.globalAdmin ? 'Keys and accounts' : 'My API keys' }}
      </button>
      <button v-if="ready" class="action" @click="signOut">Sign out</button>
    </div>
    <Accounts v-if="managing" :me="me" />
    <template v-else>
      <FleetHeader />
      <main class="frame">
        <LiveRouting />
        <QueuePanel />
        <HistoryPanel />
        <PerformancePanel />
      </main>
    </template>
    <footer class="frame"><span>Tokueue</span><a href="/status/THIRD-PARTY-NOTICES.txt">Licenses</a></footer>
  </template>
</template>
