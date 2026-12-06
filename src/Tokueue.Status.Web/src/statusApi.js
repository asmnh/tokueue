export async function fetchStatus(endpoint, filters, signal) {
  const query = new URLSearchParams(Object.entries(filters).filter(([, value]) => value !== ''))
  const url = '/api/status/v1/' + endpoint + (query.size ? '?' + query : '')
  const response = await fetch(url, {
    cache: 'no-store',
    signal: AbortSignal.any([signal, AbortSignal.timeout(6000)]),
  })
  if (!response.ok) throw new Error('Status unavailable')
  return response.json()
}
