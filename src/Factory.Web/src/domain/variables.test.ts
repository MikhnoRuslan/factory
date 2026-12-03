import { describe, expect, it } from 'vitest'
import { isReservedName, validateVariables } from './variables'

describe('project variables', () => {
  it('accepts ordinary names', () => {
    expect(validateVariables([{ name: 'ConnectionStrings__Default', value: 'x' }, { name: '_A1', value: null }])).toBeNull()
  })

  it('refuses names the factory keeps for itself', () => {
    for (const name of ['PATH', 'docker_host', 'FACTORY_RESULTS_DIR', 'Factory__Scm__GitHub__Token', 'NODE_OPTIONS', 'DYLD_X']) {
      expect(isReservedName(name)).toBe(true)
    }
    expect(validateVariables([{ name: 'PATH', value: 'x' }])).toEqual({ code: 'variable_name_reserved', name: 'PATH' })
  })

  it('refuses malformed names and names differing only in case', () => {
    expect(validateVariables([{ name: '1st', value: 'x' }])?.code).toBe('variable_name_invalid')
    expect(validateVariables([{ name: 'a-b', value: 'x' }])?.code).toBe('variable_name_invalid')
    expect(validateVariables([{ name: 'Db', value: 'x' }, { name: 'DB', value: 'y' }])).toEqual({ code: 'variable_duplicate', name: 'DB' })
  })
})
