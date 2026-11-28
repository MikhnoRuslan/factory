import { useId, useState } from 'react'
import { useParams } from 'react-router-dom'
import { useApi, useQuery } from '../api/context'
import type { CustomStep, Profile, ProfileValidationError, StepKind } from '../api/types'
import { DiffView } from '../components/DiffView'
import { usePageTitle } from '../hooks/usePageTitle'
import { useToast } from '../components/toast-context'
import { ErrorBox, ExecutorChip, Loading, Switch } from '../components/ui'

const MODELS = ['opus-5.5', 'sonnet-5.5', 'haiku-5.5', 'gpt-6.2-sol', 'gpt-6.2-astra', 'opus-5.5 + gpt-6.2-astra']
const EFFORTS = ['low', 'medium', 'high', 'xhigh'] as const
const AFTER_OPTIONS: { kind: StepKind; label: string }[] = [
  { kind: 'refinement', label: 'Refinement' },
  { kind: 'planning', label: 'Planning' },
  { kind: 'implement', label: 'Implement' },
  { kind: 'write_tests', label: 'Write tests' },
  { kind: 'critic', label: 'Critic' },
  { kind: 'acceptance', label: 'Приёмка' },
]

export function ProjectSettingsPage() {
  const { id = '' } = useParams()
  const api = useApi()
  const toast = useToast()
  const profileQ = useQuery((a) => a.getProfile(id), [id])
  const [draft, setDraft] = useState<Profile | null>(null)
  const [errors, setErrors] = useState<ProfileValidationError[]>([])
  const [showDiff, setShowDiff] = useState(false)
  usePageTitle('Настройки проекта', { label: id, to: `/projects/${id}` })

  if (profileQ.error) return <main className="main"><ErrorBox error={profileQ.error} /></main>
  const server = profileQ.data?.projectId === id ? profileQ.data : undefined
  if (!server) return <main className="main"><Loading /></main>
  // `draft` holds unsaved edits of this project only; without edits the page shows the server copy.
  const edits = draft?.projectId === id ? draft : null
  const current = edits ?? server
  const dirty = edits !== null && JSON.stringify({ ...edits, version: 0, repoChange: undefined }) !== JSON.stringify({ ...server, version: 0, repoChange: undefined })
  const visibleErrors = edits ? errors : []
  const errorFor = (path: string) => visibleErrors.find((e) => e.path === path)?.message

  const update = (fn: (p: Profile) => void) => {
    const next = structuredClone(current)
    fn(next)
    setDraft(next)
    setErrors(api.validateProfile(next))
  }

  const save = async () => {
    if (!edits) return
    const result = await api.saveProfile(edits)
    setErrors(result)
    if (result.length === 0) {
      toast('Профиль сохранён')
      setDraft(null)
    } else {
      toast('Есть ошибки — профиль не сохранён')
    }
  }

  const exportYaml = async () => {
    const yaml = await api.exportProfileYaml(id)
    const url = URL.createObjectURL(new Blob([yaml], { type: 'text/yaml' }))
    const a = document.createElement('a')
    a.href = url
    a.download = 'factory.yaml'
    a.click()
    URL.revokeObjectURL(url)
  }

  const addCustomStep = () => update((p) => {
    p.customSteps.push({ id: `cs-${Date.now()}`, name: '', kind: 'agent', after: 'implement', model: 'sonnet-5.5', prompt: '', enabled: true })
  })

  return (
    <main className="main">
      <div className="page-head">
        <h1>Настройки · {id}</h1>
        <span className="subtitle">профиль v{server.version}</span>
        <div className="actions">
          <button className="btn" onClick={exportYaml}>Экспорт factory.yaml</button>
          <button className="btn" disabled={!dirty} onClick={() => { setDraft(null); setErrors([]) }}>Сбросить</button>
          <button className="btn primary" disabled={!dirty || visibleErrors.length > 0} onClick={save}>Сохранить</button>
        </div>
      </div>

      {server.repoChange && (
        <div className="banner warn" style={{ marginBottom: 12 }}>
          <div className="grow">
            <div className="banner-title">В репозитории изменился .factory/factory.yaml</div>
            <div className="muted">Профиль в фабрике и файл в репозитории расходятся.</div>
            {showDiff && <div style={{ marginTop: 8 }}><DiffView diff={server.repoChange.diff} /></div>}
          </div>
          <div className="actions">
            <button className="btn" onClick={() => setShowDiff((v) => !v)}>{showDiff ? 'Скрыть diff' : 'Показать diff'}</button>
            <button className="btn primary" onClick={async () => { await api.importProfileFromRepo(id); setDraft(null); setShowDiff(false); toast('Профиль импортирован из репозитория') }}>Импортировать</button>
          </div>
        </div>
      )}

      {visibleErrors.length > 0 && (
        <div className="error-box" role="alert" style={{ marginBottom: 12 }}>
          {visibleErrors.map((e) => <div key={e.path}><span className="mono">{e.path}</span>: {e.message}</div>)}
        </div>
      )}

      <div className="settings-grid">
        <div className="stack">
          <div className="card">
            <div className="card-head">Шаги <span className="spacer faint">фундаментальные шаги выключить нельзя</span></div>
            {current.steps.map((s, i) => (
              <div key={s.kind} className="step-row">
                <div className="row">
                  <ExecutorChip executor={s.executor}>{s.name}</ExecutorChip>
                  {s.fundamental && <span className="lock">обязательный</span>}
                </div>
                {s.model ? (
                  <select className="select sm" aria-label={`Модель: ${s.name}`} value={s.model} onChange={(e) => update((p) => { p.steps[i]!.model = e.target.value })}>
                    {MODELS.map((m) => <option key={m} value={m}>{m}</option>)}
                  </select>
                ) : <span className="faint">—</span>}
                {s.effort ? (
                  <select className="select sm" aria-label={`Effort: ${s.name}`} value={s.effort} onChange={(e) => update((p) => { p.steps[i]!.effort = e.target.value as (typeof EFFORTS)[number] })}>
                    {EFFORTS.map((m) => <option key={m} value={m}>{m}</option>)}
                  </select>
                ) : <span className="faint">—</span>}
                <Switch label={`Включить шаг ${s.name}`} checked={s.enabled} disabled={s.fundamental} onChange={(v) => update((p) => { p.steps[i]!.enabled = v })} />
              </div>
            ))}
          </div>

          <div className="card">
            <div className="card-head">Свои шаги <span className="spacer faint">агент или команда, всегда необязательные</span></div>
            <div className="card-body stack">
              {current.customSteps.length === 0 && <div className="faint">Своих шагов нет</div>}
              {current.customSteps.map((c, i) => (
                <CustomStepEditor key={c.id} step={c} index={i} errorFor={errorFor}
                  onChange={(fn) => update((p) => fn(p.customSteps[i]!))}
                  onRemove={() => update((p) => { p.customSteps.splice(i, 1) })} />
              ))}
              <div><button className="btn" onClick={addCustomStep}>+ Добавить свой шаг</button></div>
            </div>
          </div>
        </div>

        <div className="stack">
          <div className="card">
            <div className="card-head">Пороги приёмки</div>
            <div className="card-body stack">
              <NumberField label="Mutation score, % (по изменённым строкам)" value={current.thresholds.mutation} error={errorFor('thresholds.mutation')} onChange={(v) => update((p) => { p.thresholds.mutation = v })} />
              <NumberField label="Покрытие новых строк, %" value={current.thresholds.coverage} error={errorFor('thresholds.coverage')} onChange={(v) => update((p) => { p.thresholds.coverage = v })} />
              <NumberField label="Раундов критика" value={current.thresholds.maxRounds} error={errorFor('thresholds.maxRounds')} onChange={(v) => update((p) => { p.thresholds.maxRounds = v })} />
              <NumberField label="Фиксов после приёмки" value={current.thresholds.maxFixes} error={errorFor('thresholds.maxFixes')} onChange={(v) => update((p) => { p.thresholds.maxFixes = v })} />
            </div>
          </div>
          <div className="card">
            <div className="card-head">Выпуск и параллельность</div>
            <div className="card-body stack">
              <div className="field">
                <span className="label">После приёмки</span>
                <div className="segmented" role="radiogroup" aria-label="Политика выпуска">
                  <button role="radio" aria-checked={current.release.merge === 'pr_only'} className={current.release.merge === 'pr_only' ? 'active' : ''} onClick={() => update((p) => { p.release.merge = 'pr_only' })}>Только PR</button>
                  <button role="radio" aria-checked={current.release.merge === 'auto_merge'} className={current.release.merge === 'auto_merge' ? 'active' : ''} onClick={() => update((p) => { p.release.merge = 'auto_merge' })}>Auto-merge</button>
                </div>
              </div>
              <div className="field">
                <ReviewersField value={current.release.reviewers} errors={visibleErrors.filter((e) => e.path.startsWith('release.reviewers')).map((e) => e.message)}
                  onChange={(list) => update((p) => { p.release.reviewers = list })} />
              </div>
              <NumberField label="Задач параллельно" value={current.maxParallel} error={errorFor('maxParallel')} onChange={(v) => update((p) => { p.maxParallel = v })} />
            </div>
          </div>
        </div>
      </div>
    </main>
  )
}

function NumberField({ label, value, error, onChange }: { label: string; value: number; error?: string; onChange: (v: number) => void }) {
  const id = useId()
  return (
    <div className="field">
      <label htmlFor={id}>{label}</label>
      <input id={id} className="input" type="number" value={Number.isFinite(value) ? value : ''} aria-invalid={!!error}
        onChange={(e) => onChange(e.target.value === '' ? Number.NaN : Number(e.target.value))} />
      {error && <span className="field-error">{error}</span>}
    </div>
  )
}

function CustomStepEditor({ step, index, errorFor, onChange, onRemove }: {
  step: CustomStep
  index: number
  errorFor: (path: string) => string | undefined
  onChange: (fn: (s: CustomStep) => void) => void
  onRemove: () => void
}) {
  const at = `customSteps[${index}]`
  return (
    <div className="card" style={{ padding: 10 }}>
      <div className="row wrap" style={{ alignItems: 'flex-start' }}>
        <div className="field grow">
          <label htmlFor={`${at}-name`}>Имя</label>
          <input id={`${at}-name`} className="input sm" value={step.name} placeholder="api-contract-check" aria-invalid={!!errorFor(`${at}.name`)} onChange={(e) => onChange((s) => { s.name = e.target.value })} />
          {errorFor(`${at}.name`) && <span className="field-error">{errorFor(`${at}.name`)}</span>}
        </div>
        <div className="field">
          <label htmlFor={`${at}-kind`}>Тип</label>
          <select id={`${at}-kind`} className="select sm" value={step.kind} onChange={(e) => onChange((s) => { s.kind = e.target.value as CustomStep['kind'] })}>
            <option value="agent">агент</option>
            <option value="command">команда</option>
          </select>
        </div>
        <div className="field">
          <label htmlFor={`${at}-after`}>После шага</label>
          <select id={`${at}-after`} className="select sm" value={step.after} onChange={(e) => onChange((s) => { s.after = e.target.value as StepKind })}>
            {AFTER_OPTIONS.map((o) => <option key={o.kind} value={o.kind}>{o.label}</option>)}
          </select>
        </div>
        <div className="field">
          <span className="label">Вкл</span>
          <Switch label={`Включить свой шаг ${step.name || index + 1}`} checked={step.enabled} onChange={(v) => onChange((s) => { s.enabled = v })} />
        </div>
      </div>
      {step.kind === 'agent' ? (
        <div className="row wrap" style={{ marginTop: 8, alignItems: 'flex-start' }}>
          <div className="field">
            <label htmlFor={`${at}-model`}>Модель</label>
            <select id={`${at}-model`} className="select sm" value={step.model ?? 'sonnet-5.5'} onChange={(e) => onChange((s) => { s.model = e.target.value })}>
              {MODELS.map((m) => <option key={m} value={m}>{m}</option>)}
            </select>
          </div>
          <div className="field grow">
            <label htmlFor={`${at}-prompt`}>Промпт (файл в .factory/prompts/)</label>
            <input id={`${at}-prompt`} className="input sm" value={step.prompt ?? ''} placeholder="prompts/api-contract.md" aria-invalid={!!errorFor(`${at}.prompt`)} onChange={(e) => onChange((s) => { s.prompt = e.target.value })} />
            {errorFor(`${at}.prompt`) && <span className="field-error">{errorFor(`${at}.prompt`)}</span>}
          </div>
        </div>
      ) : (
        <div className="field" style={{ marginTop: 8 }}>
          <label htmlFor={`${at}-run`}>Команда (скрипт в .factory/hooks/)</label>
          <input id={`${at}-run`} className="input sm" value={step.run ?? ''} placeholder="hooks/check-migrations.sh" aria-invalid={!!errorFor(`${at}.run`)} onChange={(e) => onChange((s) => { s.run = e.target.value })} />
          {errorFor(`${at}.run`) && <span className="field-error">{errorFor(`${at}.run`)}</span>}
        </div>
      )}
      <div style={{ marginTop: 8 }}><button className="btn ghost danger" onClick={onRemove}>Удалить шаг</button></div>
    </div>
  )
}

/** Keeps the raw text while typing (commas included) and commits the parsed list on blur. */
function ReviewersField({ value, errors, onChange }: { value: string[]; errors: string[]; onChange: (list: string[]) => void }) {
  const id = useId()
  // Raw text is kept while editing so a trailing comma survives; the parsed list reaches the draft on every keystroke.
  const [text, setText] = useState<string | null>(null)
  const parse = (raw: string) => raw.split(',').map((x) => x.trim()).filter(Boolean)
  const commit = () => setText(null)
  return (
    <div className="field">
      <label htmlFor={id}>Ревьюеры PR (через запятую)</label>
      <input id={id} className="input" value={text ?? value.join(', ')} aria-invalid={errors.length > 0}
        onChange={(e) => { setText(e.target.value); onChange(parse(e.target.value)) }} onBlur={commit} onKeyDown={(e) => { if (e.key === 'Enter') commit() }} />
      {errors.map((m) => <span key={m} className="field-error">{m}</span>)}
    </div>
  )
}
