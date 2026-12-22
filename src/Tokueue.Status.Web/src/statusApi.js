let shared = false
let accessToken
let onUnauthorized

export function useSharedAdmin() {
  setAccessToken(null)
  shared = true
}

export function setAccessToken(token, expired) {
  shared = false
  accessToken = token
  onUnauthorized = expired
}

export async function dashboard(endpoint, options = {}) {
  if (!shared && !accessToken) throw new Error('Sign in to continue')
  const response = await fetch('/api/status/v1/' + endpoint, {
    ...options,
    cache: 'no-store',
    redirect: 'error',
    headers: {
      ...(options.method && options.method !== 'GET' ? { 'X-Tokueue-Dashboard': '1' } : {}),
      ...(shared ? {} : { Authorization: 'Bearer ' + accessToken }),
      ...(options.body ? { 'Content-Type': 'application/json' } : {}),
    },
  })
  if (response.status === 401) onUnauthorized?.()
  if (!response.ok) throw new Error('Status unavailable')
  return response.status === 204 ? null : response.json()
}

export function fetchStatus(endpoint, filters, signal) {
  const query = new URLSearchParams(Object.entries(filters).filter(([, value]) => value !== ''))
  return dashboard(endpoint + (query.size ? '?' + query : ''), {
    signal: AbortSignal.any([signal, AbortSignal.timeout(6000)]),
  })
}
