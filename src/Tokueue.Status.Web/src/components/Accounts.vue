<script setup>
import { onMounted, ref } from 'vue'
import { dashboard } from '../statusApi.js'

const { me } = defineProps({ me: { type: Object, required: true } })
const keys = ref([])
const accounts = ref([])
const edit = ref(null)
const grant = ref(null)
const revealed = ref(null)
const pending = ref(null)
const message = ref('')
const busy = ref(false)

async function run(action) {
  if (busy.value) return
  busy.value = true
  message.value = ''
  try {
    await action()
  } catch {
    message.value = 'Could not complete the action. Check your permissions, key encryption and settings.'
  } finally {
    busy.value = false
  }
}

async function refresh() {
  pending.value = null
  revealed.value = null
  keys.value = await dashboard('keys')
  if (me.globalAdmin) accounts.value = await dashboard('accounts')
}

function saveKey() {
  run(async () => {
    const { id, name, requestValidator, responseValidator, allowWithoutVerification } = edit.value
    await dashboard(id ? 'keys/' + id : 'keys', {
      method: id ? 'PUT' : 'POST',
      body: JSON.stringify({ name, requestValidator: requestValidator || null, responseValidator: responseValidator || null, allowWithoutVerification }),
    })
    edit.value = null
    await refresh()
    message.value = id ? 'Key settings saved.' : 'API key created. Select Reveal to read or copy it.'
  })
}

function saveGrant() {
  run(async () => {
    const { id, globalAdmin, keyIds } = grant.value
    await dashboard('accounts/' + id, {
      method: 'PUT',
      body: JSON.stringify({ globalAdmin, keyIds: globalAdmin ? [] : keyIds }),
    })
    grant.value = null
    await refresh()
    message.value = 'Permissions saved.'
  })
}

function confirmChange(key, action) {
  revealed.value = null
  message.value = ''
  pending.value = { id: key.id, action }
}

function applyChange() {
  run(async () => {
    const { id, action } = pending.value
    pending.value = null
    revealed.value = null
    await dashboard('keys/' + id + '/' + action, { method: 'POST' })
    if (action === 'revoke') {
      keys.value = keys.value.filter(key => key.id !== id)
      if (edit.value?.id === id) edit.value = null
      if (grant.value) grant.value.keyIds = grant.value.keyIds.filter(keyId => keyId !== id)
    }
    message.value = action === 'rotate'
      ? 'Key rotated. Reveal the replacement and update every client using this key.'
      : 'Key revoked. Clients can no longer use it.'
    try {
      await refresh()
    } catch {
      message.value += ' Refresh to reload the latest settings.'
    }
  })
}

function reveal(id) {
  run(async () => {
    revealed.value = null
    const { secret } = await dashboard('keys/' + id + '/secret')
    revealed.value = { id, secret }
  })
}

async function copy() {
  try {
    await navigator.clipboard.writeText(revealed.value.secret)
    message.value = 'Key copied.'
  } catch {
    message.value = 'Clipboard unavailable. Select and copy the revealed key manually.'
  }
}

onMounted(() => run(refresh))
</script>

<template>
  <main class="frame management">
    <div class="account-bar">
      <h1>API keys</h1>
      <button class="action" :disabled="busy" @click="run(refresh)">Refresh</button>
      <button v-if="me.globalAdmin" class="action primary" @click="edit = { name: '', allowWithoutVerification: false }">New API key</button>
    </div>
    <p v-if="message" role="status">{{ message }}</p>
    <form v-if="edit" class="panel" @submit.prevent="saveKey">
      <h2>{{ edit.id ? 'Edit key' : 'Generate a key' }}</h2>
      <label>Name <input v-model.trim="edit.name" required maxlength="100"></label>
      <p>Optional validators receive the full body. Only use trusted endpoints.</p>
      <label>Request validator <input v-model.trim="edit.requestValidator" type="url" maxlength="2048" placeholder="https://"></label>
      <label>Response validator <input v-model.trim="edit.responseValidator" type="url" maxlength="2048" placeholder="https://"></label>
      <label><input v-model="edit.allowWithoutVerification" type="checkbox"> Allow without verification on connection failure, timeout, 404 or 504</label>
      <button class="action primary" :disabled="busy">{{ edit.id ? 'Save settings' : 'Generate key' }}</button>
      <button type="button" class="action" @click="edit = null">Cancel</button>
    </form>
    <p v-if="!busy && !keys.length">{{ me.globalAdmin ? 'No active API keys.' : 'No keys assigned. Give your account ID above to a global admin, then reload after access is granted.' }}</p>
    <article v-for="key in keys" :key="key.id" class="panel">
      <div class="account-bar">
        <div><strong>{{ key.name }}</strong><small>{{ key.id }}</small></div>
        <template v-if="revealed?.id === key.id">
          <button class="action" @click="copy">Copy</button>
          <button class="action" @click="revealed = null">Hide</button>
        </template>
        <button v-else-if="key.readable" class="action" :disabled="busy" @click="reveal(key.id)">Reveal</button>
        <small v-else>Verifier only</small>
        <template v-if="me.globalAdmin">
          <button class="action" :disabled="busy" @click="edit = { ...key }; revealed = null; pending = null">Edit</button>
          <button class="action" :disabled="busy" @click="confirmChange(key, 'rotate')">Rotate</button>
          <button class="action destructive" :disabled="busy" @click="confirmChange(key, 'revoke')">Revoke</button>
        </template>
      </div>
      <div v-if="me.globalAdmin && pending?.id === key.id" class="key-confirm">
        <p v-if="pending.action === 'rotate'">Rotate <strong>{{ key.name }}</strong>? The current credential stops working immediately. Assignments and validators stay in place.</p>
        <p v-else>Revoke <strong>{{ key.name }}</strong>? All clients using this key lose access immediately. This cannot be undone.</p>
        <button class="action destructive" :disabled="busy" @click="applyChange">
          {{ pending.action === 'rotate' ? 'Confirm rotation' : 'Confirm revocation' }}
        </button>
        <button class="action" @click="pending = null">Cancel</button>
      </div>
      <code v-if="revealed?.id === key.id">{{ revealed.secret }}</code>
      <small v-if="key.requestValidator || key.responseValidator">
        {{ [key.requestValidator && 'Request', key.responseValidator && 'Response'].filter(Boolean).join(' + ') }} validation ·
        {{ key.allowWithoutVerification ? 'Allow if unavailable' : 'Block if unavailable' }}
      </small>
    </article>
    <template v-if="me.globalAdmin && accounts.length">
      <h2>Accounts</h2>
      <article v-for="account in accounts" :key="account.id" class="panel">
        <div class="account-bar">
          <div>{{ account.subject }} {{ account.id === me.id ? '(you)' : '' }}
            <small>{{ account.globalAdmin ? 'Global admin · all keys' : account.keyIds.length + ' keys assigned' }}</small>
          </div>
          <button v-if="account.id !== me.id" class="action" @click="grant = { ...account, keyIds: [...account.keyIds] }">Permissions</button>
        </div>
        <form v-if="grant?.id === account.id" @submit.prevent="saveGrant">
          <label><input v-model="grant.globalAdmin" type="checkbox"> Global admin · manage accounts and all keys</label>
          <template v-if="!grant.globalAdmin">
            <label v-for="key in keys" :key="key.id">
              <input v-model="grant.keyIds" type="checkbox" :value="key.id"> {{ key.name }} · {{ key.id }}
            </label>
          </template>
          <button class="action primary" :disabled="busy">Save permissions</button>
          <button type="button" class="action" @click="grant = null">Cancel</button>
        </form>
      </article>
    </template>
  </main>
</template>
