/** Rules for the addresses a project's mail goes to (T-014); the same as the factory's `NotificationRecipients`. */

export const MAX_RECIPIENTS = 50
const MAX_LENGTH = 254

// A dot-atom local part (no leading, trailing or double dots) @ domain labels that neither start nor end with a hyphen,
// in printable ASCII without the characters that separate or quote addresses in a mail header.
const ADDRESS = /^[A-Za-z0-9!#$%&'*+/=?^_`{|}~-]+(\.[A-Za-z0-9!#$%&'*+/=?^_`{|}~-]+)*@[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)+$/

export function isAddress(value: string): boolean {
  return value.length > 0 && value.length <= MAX_LENGTH && ADDRESS.test(value)
}

/** The addresses of a text field: one per line, or separated by commas, semicolons or spaces. */
export function parseRecipients(text: string): string[] {
  return text.split(/[\s,;]+/).filter((a) => a.length > 0)
}

export type RecipientsProblem = { code: 'recipient_invalid'; address: string } | { code: 'recipients_too_many' }

/** The addresses trimmed, without empty entries and repeats (addresses do not differ by case), or the first problem. */
export function normalizeRecipients(input: readonly string[]): { addresses: string[] } | RecipientsProblem {
  const addresses: string[] = []
  const seen = new Set<string>()
  for (const raw of input) {
    const address = raw.trim()
    if (address === '') continue
    if (!isAddress(address)) return { code: 'recipient_invalid', address }
    const key = address.toLowerCase()
    if (seen.has(key)) continue
    seen.add(key)
    addresses.push(address)
  }
  return addresses.length > MAX_RECIPIENTS ? { code: 'recipients_too_many' } : { addresses }
}
