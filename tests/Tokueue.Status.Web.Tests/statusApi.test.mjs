import assert from 'node:assert/strict'
import { test } from 'node:test'
import { fetchStatus } from '../../src/Tokueue.Status.Web/src/statusApi.js'

test('status transport uses same-origin GET, encodes filters and rejects unavailable responses', async ({ mock }) => {
  const request = mock.method(globalThis, 'fetch', async () => ({ ok: true, json: async () => ({ queued: 1 }) }))
  const cancellation = new AbortController()
  assert.deepEqual(await fetchStatus('running', { source: 'a/b +?', rig: '', model: 'local' }, cancellation.signal), { queued: 1 })
  const [[url, options]] = request.mock.calls.map(call => call.arguments)
  assert.equal(url, '/api/status/v1/running?source=a%2Fb+%2B%3F&model=local')
  assert.equal(options.cache, 'no-store')
  assert.equal(options.method, undefined)
  cancellation.abort()
  assert.equal(options.signal.aborted, true)
  request.mock.mockImplementation(async () => ({ ok: false, status: 503 }))
  await assert.rejects(fetchStatus('live', {}, new AbortController().signal), /Status unavailable/)
})
