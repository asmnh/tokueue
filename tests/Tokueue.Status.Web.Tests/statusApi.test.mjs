import assert from 'node:assert/strict'
import { test } from 'node:test'
import { fetchStatus, setAccessToken } from '../../src/Tokueue.Status.Web/src/statusApi.js'

test('status transport uses same-origin GET, encodes filters and rejects unavailable responses', async ({ mock }) => {
  const request = mock.method(globalThis, 'fetch', async () => ({ ok: true, json: async () => ({ queued: 1 }) }))
  await assert.rejects(fetchStatus('live', {}, new AbortController().signal), /Sign in/)
  assert.equal(request.mock.callCount(), 0)
  setAccessToken('access-token')
  const cancellation = new AbortController()
  assert.deepEqual(await fetchStatus('running', { source: 'a/b +?', rig: '', model: 'local' }, cancellation.signal), { queued: 1 })
  const [[url, options]] = request.mock.calls.map(call => call.arguments)
  assert.equal(url, '/api/status/v1/running?source=a%2Fb+%2B%3F&model=local')
  assert.equal(options.headers.Authorization, 'Bearer access-token')
  assert.equal(options.cache, 'no-store')
  assert.equal(options.method, undefined)
  cancellation.abort()
  assert.equal(options.signal.aborted, true)
  request.mock.mockImplementation(async () => ({ ok: false, status: 503 }))
  await assert.rejects(fetchStatus('live', {}, new AbortController().signal), /Status unavailable/)
})

test('dashboard mutations use JSON and expire the session on unauthorized requests', async ({ mock }) => {
  const { dashboard } = await import('../../src/Tokueue.Status.Web/src/statusApi.js')
  let expired = false
  setAccessToken('token', () => { expired = true })
  const request = mock.method(globalThis, 'fetch', async () => ({ ok: true, status: 204 }))
  assert.equal(await dashboard('keys', { method: 'PUT', body: '{}' }), null)
  const [, options] = request.mock.calls[0].arguments
  assert.equal(options.headers['X-Tokueue-Dashboard'], '1')
  assert.equal(options.headers['Content-Type'], 'application/json')
  assert.equal(options.redirect, 'error')
  request.mock.mockImplementation(async () => ({ ok: false, status: 401 }))
  await assert.rejects(dashboard('me'))
  assert.ok(expired)
})

test('OIDC uses the project audience and a same-origin code callback', async () => {
  const { settings } = await import('../../src/Tokueue.Status.Web/src/oidc.js')
  const config = settings({ authority: 'https://issuer.example', clientId: 'browser', audience: '123' }, 'https://router.example', {})
  assert.equal(config.response_type, 'code')
  assert.equal(config.client_id, 'browser')
  assert.equal(config.redirect_uri, 'https://router.example/status')
  assert.equal(config.post_logout_redirect_uri, config.redirect_uri)
  assert.ok(config.scope.includes('urn:zitadel:iam:org:project:id:123:aud'))
})

test('only an explicit no-content response enables shared dashboard requests', async ({ mock }) => {
  const { connect } = await import('../../src/Tokueue.Status.Web/src/oidc.js')
  const { dashboard } = await import('../../src/Tokueue.Status.Web/src/statusApi.js')
  const request = mock.method(globalThis, 'fetch', async () => ({ ok: false, status: 503 }))
  await assert.rejects(connect(), /OIDC unavailable/)
  request.mock.mockImplementation(async () => ({ ok: true, status: 204 }))
  assert.equal(await connect(), null)
  await dashboard('me')
  assert.equal('Authorization' in request.mock.calls.at(-1).arguments[1].headers, false)
  await dashboard('keys/id/revoke', { method: 'POST' })
  assert.equal(request.mock.calls.at(-1).arguments[1].headers['X-Tokueue-Dashboard'], '1')
  setAccessToken(null)
  await assert.rejects(dashboard('me'), /Sign in/)
})
