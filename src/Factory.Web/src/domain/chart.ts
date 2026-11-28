/** Nice tick step (1, 2, 5 × 10^n) so labels are round numbers, integers for counts. */
export function niceScale(rawMax: number, targetTicks = 4) {
  if (rawMax <= 0) return { max: 1, step: 1 }
  const raw = rawMax / targetTicks
  const pow = 10 ** Math.floor(Math.log10(raw))
  const n = raw / pow
  const step = (n <= 1 ? 1 : n <= 2 ? 2 : n <= 5 ? 5 : 10) * pow
  return { max: Math.ceil(rawMax / step) * step, step }
}
