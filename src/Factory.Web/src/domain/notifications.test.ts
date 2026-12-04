import { describe, expect, it } from 'vitest'
import { isAddress, MAX_RECIPIENTS, normalizeRecipients, parseRecipients } from './notifications'

describe('notification recipients', () => {
  it('takes plain addresses only', () => {
    expect(isAddress('alice@acme.example')).toBe(true)
    expect(isAddress('Alice <alice@acme.example>')).toBe(false)
    expect(isAddress('alice@localhost')).toBe(false)
  })

  it('splits a text field by lines, commas, semicolons and spaces', () => {
    expect(parseRecipients('a@acme.example\r\nb@acme.example, c@acme.example;d@acme.example')).toEqual([
      'a@acme.example', 'b@acme.example', 'c@acme.example', 'd@acme.example',
    ])
  })

  it('drops repeats that differ by case and names the first bad address', () => {
    expect(normalizeRecipients(['a@acme.example', 'A@acme.example', ' '])).toEqual({ addresses: ['a@acme.example'] })
    expect(normalizeRecipients(['a@acme.example', 'bob'])).toEqual({ code: 'recipient_invalid', address: 'bob' })
    const many = Array.from({ length: MAX_RECIPIENTS + 1 }, (_, i) => `u${i}@acme.example`)
    expect(normalizeRecipients(many)).toEqual({ code: 'recipients_too_many' })
  })
})
