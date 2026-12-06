const number = new Intl.NumberFormat(undefined, { maximumFractionDigits: 1 })

export function elapsed(seconds) {
  if (seconds == null) return '—'
  if (seconds < 60) return number.format(seconds) + ' s'
  if (seconds < 3600) return Math.floor(seconds / 60) + 'm ' + Math.floor(seconds % 60) + 's'
  return Math.floor(seconds / 3600) + 'h ' + Math.floor(seconds / 60 % 60) + 'm'
}

export const count = value => value == null ? '—' : number.format(value)
export const percent = value => value == null ? '—' : count(100 * value) + '%'

export function date(value, timeZone) {
  return new Intl.DateTimeFormat(undefined, {
    timeZone, month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit',
  }).format(new Date(value))
}
