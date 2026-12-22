import { useSharedAdmin } from './statusApi.js'
import { UserManager, WebStorageStateStore } from 'oidc-client-ts'

export function settings({ authority, clientId, audience }, origin, storage) {
  return {
    authority,
    client_id: clientId,
    redirect_uri: origin + '/status',
    post_logout_redirect_uri: origin + '/status',
    response_type: 'code',
    scope: 'openid profile urn:zitadel:iam:org:project:id:' + audience + ':aud',
    automaticSilentRenew: false,
    loadUserInfo: false,
    userStore: new WebStorageStateStore({ store: storage }),
    stateStore: new WebStorageStateStore({ store: storage }),
  }
}

export async function connect() {
  const response = await fetch('/api/status/oidc', { cache: 'no-store', redirect: 'error' })
  if (response.status === 204) {
    useSharedAdmin()
    return null
  }
  if (!response.ok) throw new Error('OIDC unavailable')
  return new UserManager(settings(await response.json(), location.origin, sessionStorage))
}

export async function currentUser(manager) {
  const params = new URLSearchParams(location.search)
  if (params.has('code') || params.has('error')) {
    const url = location.href
    history.replaceState(null, '', '/status')
    return manager.signinRedirectCallback(url)
  }
  return manager.getUser()
}
