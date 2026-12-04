import { useId, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { Link } from 'react-router-dom'
import { useApi, useQuery } from '../../api/context'
import type { CustomStep, GateSetting, Profile, SkillOption, Stage, StepKind } from '../../api/types'
import { useToast } from '../../components/toast-context'
import { ExecutorChip, Switch } from '../../components/ui'
import { anchorsOf, STAGES, stageRows } from '../../domain/profile'
import { stepDescription, stepName } from '../../domain/task'
import { Hint, TipRow } from '../../components/Tooltip'
import { DEFAULT_BRANCH_TEMPLATE } from '../../domain/branch'
import { useNow } from '../../hooks/useNow'
import i18n, { validationText } from '../../i18n'
import { GateDetails } from './GateDetails'
import { gateText } from './gateText'

const MODELS = ['fable-5.2', 'opus-5.5', 'sonnet-5.5', 'haiku-5.5', 'gpt-6.2-sol', 'gpt-6.2-astra']
const EFFORTS = ['low', 'medium', 'high', 'xhigh'] as const
const COLLAPSED_KEY = 'df.settings.collapsedStages'
/** Steps whose stage select should regain focus after the step moved to another stage and remounted. */
const pendingFocus = new Set<string>()

type ErrorFor = (path: string) => string | undefined
type Update = (fn: (p: Profile) => void) => void

/** Collapsed groups are a per-viewer convenience, so they live in the browser only. */
function useCollapsedStages() {
  const [collapsed, setCollapsed] = useState<Stage[]>(() => {
    try {
      const value: unknown = JSON.parse(localStorage.getItem(COLLAPSED_KEY) ?? '[]')
      return Array.isArray(value) ? value.filter((s): s is Stage => STAGES.includes(s as Stage)) : []
    } catch {
      return []
    }
  })
  const save = (next: Stage[]) => {
    setCollapsed(next)
    try { localStorage.setItem(COLLAPSED_KEY, JSON.stringify(next)) } catch { /* storage blocked: keep it in memory */ }
  }
  return {
    isCollapsed: (stage: Stage) => collapsed.includes(stage),
    toggle: (stage: Stage) => save(collapsed.includes(stage) ? collapsed.filter((s) => s !== stage) : [...collapsed, stage]),
    expand: (stage: Stage) => { if (collapsed.includes(stage)) save(collapsed.filter((s) => s !== stage)) },
  }
}

const anchorLabel = (kind: StepKind) => stepName({ kind, name: '' })

/** Steps of the profile grouped by pipeline stage; custom steps are added to a chosen stage and removed in place. */
export function StepsByStage({ profile, errorFor, reviewerErrors, update }: { profile: Profile; errorFor: ErrorFor; reviewerErrors: string[]; update: Update }) {
  const { t } = useTranslation()
  const toast = useToast()
  const stages = useCollapsedStages()
  const [adding, setAdding] = useState(false)
  // Open editors are tracked by step id, so they survive a move to another stage or a deletion above.
  const [editing, setEditing] = useState<string[]>([])
  const toggleEditing = (id: string) => setEditing((list) => (list.includes(id) ? list.filter((x) => x !== id) : [...list, id]))

  const remove = (index: number) => {
    const step = profile.customSteps[index]
    update((p) => { p.customSteps.splice(index, 1) })
    if (step) toast.success(() => i18n.t('settings.custom.removed', { name: step.name || i18n.t('settings.custom.unnamed') }))
  }

  return (
    <div className="stack">
      <div className="section-head">
        <span className="section-title">{t('settings.steps.title')}</span>
        <span className="faint">{t('settings.steps.hint')}</span>
        <button className="btn spacer" onClick={() => setAdding(true)} disabled={adding}>{t('settings.addForm.open')}</button>
      </div>

      {adding && (
        <AddStepForm profile={profile} onCancel={() => setAdding(false)}
          onAdd={(step) => {
            update((p) => { p.customSteps.push(step) })
            stages.expand(step.stage)
            setAdding(false)
            toast.success(() => i18n.t('settings.custom.added', { name: step.name, stage: i18n.t(`settings.stages.${step.stage}.title`) }))
          }} />
      )}

      {STAGES.map((stage) => (
        <StageGroup key={stage} stage={stage} profile={profile} errorFor={errorFor} reviewerErrors={reviewerErrors} update={update}
          collapsed={stages.isCollapsed(stage)} onToggle={() => stages.toggle(stage)} onRemove={remove}
          editing={editing} onToggleEditing={toggleEditing} onMoved={(id, to) => { stages.expand(to); setEditing((list) => (list.includes(id) ? list : [...list, id])) }} />
      ))}
    </div>
  )
}

function StageGroup({ stage, profile, errorFor, reviewerErrors, update, collapsed, onToggle, onRemove, editing, onToggleEditing, onMoved }: {
  stage: Stage
  profile: Profile
  errorFor: ErrorFor
  reviewerErrors: string[]
  update: Update
  collapsed: boolean
  onToggle: () => void
  onRemove: (index: number) => void
  editing: string[]
  onToggleEditing: (id: string) => void
  onMoved: (id: string, to: Stage) => void
}) {
  const { t } = useTranslation()
  const bodyId = useId()
  const rows = stageRows(profile, stage)
  const customCount = rows.filter((r) => r.type === 'custom').length
  const hasErrors = rows.some((r) => r.type === 'custom' && ['name', 'after', 'prompt', 'run'].some((f) => errorFor(`customSteps[${r.index}].${f}`)))

  return (
    <section className={`card stage${collapsed ? ' collapsed' : ''}`} aria-labelledby={`${bodyId}-title`}>
      <button className="stage-head" aria-expanded={!collapsed} aria-controls={bodyId} onClick={onToggle}>
        <span className="chevron" aria-hidden>›</span>
        <span id={`${bodyId}-title`} className="stage-title">{t(`settings.stages.${stage}.title`)}</span>
        <span className="faint">{t(`settings.stages.${stage}.hint`)}</span>
        {hasErrors && <span className="chip failed">{t('settings.steps.hasErrors')}</span>}
        <span className="spacer faint">
          {t('settings.steps.count', { count: rows.length })}
          {customCount > 0 && ` · ${t('settings.steps.customCount', { count: customCount })}`}
          {stage === 'acceptance' && ` · ${t('settings.gates.count', { on: profile.gates.filter((g) => g.enabled).length, total: profile.gates.length })}`}
        </span>
      </button>
      <div id={bodyId} hidden={collapsed}>
        {rows.map((row) => row.type === 'builtin'
          ? (
            <div key={row.step.kind}>
              <BuiltinRow step={row.step} index={row.index} update={update} />
              {/* The acceptance and publish steps carry their own settings, as in the diagram. */}
              {row.step.kind === 'planning' && <PlanningParts step={row.step} index={row.index} update={update} />}
              {row.step.kind === 'acceptance' && <AcceptanceGates profile={profile} errorFor={errorFor} update={update} />}
              {row.step.kind === 'publish' && <ReleaseSettings profile={profile} reviewerErrors={reviewerErrors} branchError={errorFor('release.branch')} update={update} />}
            </div>
          )
          : <CustomRow key={row.step.id} step={row.step} index={row.index} errorFor={errorFor} skillOptions={profile.skillOptions ?? []}
              editing={editing.includes(row.step.id)} onToggleEditing={() => onToggleEditing(row.step.id)} onMoved={(to) => onMoved(row.step.id, to)}
              onChange={(fn) => update((p) => fn(p.customSteps[row.index]!))} onRemove={() => onRemove(row.index)} />)}
      </div>
    </section>
  )
}

/** Planning's second plan and synthesis (ADR-0005, T-034): plan 1 is the step's own model above. */
function PlanningParts({ step, index, update }: { step: Profile['steps'][number]; index: number; update: Update }) {
  const { t } = useTranslation()
  const second = step.secondPlan
  const synthesis = step.synthesis
  if (!second || !synthesis) return null
  const secondName = t('settings.planning.secondPlan')
  const synthesisName = t('settings.planning.synthesis')
  return (
    <>
      <TipRow className="step-row sub-step" text={t('settings.planning.secondPlanHint')}>
        <span className="sub-step-name">{secondName}</span>
        <select className="select sm" aria-label={t('settings.steps.model', { step: secondName })} value={second.model} disabled={!second.enabled}
          onChange={(e) => update((p) => { p.steps[index]!.secondPlan!.model = e.target.value })}>
          {MODELS.map((m) => <option key={m} value={m}>{m}</option>)}
        </select>
        <select className="select sm" aria-label={t('settings.steps.effort', { step: secondName })} value={second.effort} disabled={!second.enabled}
          onChange={(e) => update((p) => { p.steps[index]!.secondPlan!.effort = e.target.value as (typeof EFFORTS)[number] })}>
          {EFFORTS.map((m) => <option key={m} value={m}>{m}</option>)}
        </select>
        <Switch label={t('settings.steps.enable', { step: secondName })} checked={second.enabled} onChange={(v) => update((p) => { p.steps[index]!.secondPlan!.enabled = v })} />
      </TipRow>
      <TipRow className="step-row sub-step" text={t('settings.planning.synthesisHint')}>
        <span className={`sub-step-name${second.enabled ? '' : ' faint'}`}>{synthesisName}</span>
        <select className="select sm" aria-label={t('settings.steps.model', { step: synthesisName })} value={synthesis.model} disabled={!second.enabled}
          onChange={(e) => update((p) => { p.steps[index]!.synthesis!.model = e.target.value })}>
          {MODELS.map((m) => <option key={m} value={m}>{m}</option>)}
        </select>
        <select className="select sm" aria-label={t('settings.steps.effort', { step: synthesisName })} value={synthesis.effort} disabled={!second.enabled}
          onChange={(e) => update((p) => { p.steps[index]!.synthesis!.effort = e.target.value as (typeof EFFORTS)[number] })}>
          {EFFORTS.map((m) => <option key={m} value={m}>{m}</option>)}
        </select>
        <span />
      </TipRow>
    </>
  )
}

function BuiltinRow({ step, index, update }: { step: Profile['steps'][number]; index: number; update: Update }) {
  const { t } = useTranslation()
  const name = stepName(step)
  return (
    <TipRow className="step-row" text={stepDescription(step)}>
      <div className="step-cell">
        <div className="row">
          <ExecutorChip executor={step.executor}>{name}</ExecutorChip>
          {step.fundamental && <span className="lock">{t('settings.steps.fundamental')}</span>}
        </div>
        {step.skills && step.skills.length > 0 && (
          <div className={`step-skills${step.enabled ? '' : ' off'}`} aria-label={t('settings.steps.skills', { step: name })}>
            <span className="faint">{t('settings.steps.skillsLabel')}</span>
            {step.skills.map((s) => (
              <span key={`${s.source}:${s.name}`} className={`skill ${s.source}`}>
                {s.name}{s.source === 'project' && <span className="skill-source">{t('settings.steps.projectSkill')}</span>}
              </span>
            ))}
          </div>
        )}
      </div>
      {step.model ? (
        <select className="select sm" aria-label={t('settings.steps.model', { step: name })} value={step.model} onChange={(e) => update((p) => { p.steps[index]!.model = e.target.value })}>
          {MODELS.map((m) => <option key={m} value={m}>{m}</option>)}
        </select>
      ) : <span className="faint">—</span>}
      {step.effort ? (
        <select className="select sm" aria-label={t('settings.steps.effort', { step: name })} value={step.effort} onChange={(e) => update((p) => { p.steps[index]!.effort = e.target.value as (typeof EFFORTS)[number] })}>
          {EFFORTS.map((m) => <option key={m} value={m}>{m}</option>)}
        </select>
      ) : <span className="faint">—</span>}
      <Switch label={t('settings.steps.enable', { step: name })} checked={step.enabled} disabled={step.fundamental} onChange={(v) => update((p) => { p.steps[index]!.enabled = v })} />
    </TipRow>
  )
}

function CustomRow({ step, index, errorFor, skillOptions, editing, onToggleEditing, onMoved, onChange, onRemove }: {
  step: CustomStep
  index: number
  errorFor: ErrorFor
  skillOptions: SkillOption[]
  editing: boolean
  onToggleEditing: () => void
  onMoved: (to: Stage) => void
  onChange: (fn: (s: CustomStep) => void) => void
  onRemove: () => void
}) {
  const { t } = useTranslation()
  const at = `customSteps[${index}]`
  const invalid = ['name', 'after', 'prompt', 'run'].some((f) => errorFor(`${at}.${f}`))
  const name = step.name || t('settings.custom.unnamed')
  // An invalid step stays open so its errors are visible without hunting for them.
  const open = editing || invalid
  return (
    <div className={`custom-row${invalid ? ' invalid' : ''}`}>
      <TipRow className="step-row" text={stepDescription({ kind: 'custom', description: step.description, customKind: step.kind })}>
        <div className="step-cell">
          <div className="row wrap">
            <span className="chip custom">{t('settings.custom.badge')}</span>
            <span className="mono">{name}</span>
            <span className="faint">{step.kind === 'agent' ? t('settings.custom.agent') : t('settings.custom.command')} · {t('settings.custom.afterLabel', { step: anchorLabel(step.after) })}</span>
          </div>
          {step.kind === 'agent' && (step.skills ?? []).length > 0 && (
            <div className={`step-skills${step.enabled ? '' : ' off'}`} aria-label={t('settings.steps.skills', { step: name })}>
              <span className="faint">{t('settings.steps.skillsLabel')}</span>
              {(step.skills ?? []).map((path) => (
                <span key={path} className="skill project">
                  {skillNameOf(path)}<span className="skill-source">{t('settings.steps.projectSkill')}</span>
                </span>
              ))}
            </div>
          )}
        </div>
        <span className="faint mono ellipsis">{step.kind === 'agent' ? step.model : step.run || '—'}</span>
        <div className="row row-actions">
          <button className="btn ghost sm" aria-expanded={open} onClick={onToggleEditing} disabled={invalid}>
            {open ? t('settings.custom.done') : t('settings.custom.edit')}
          </button>
          <Hint text={t('settings.custom.delete', { name })} align="end"><button className="icon-btn danger" aria-label={t('settings.custom.delete', { name })} onClick={onRemove}>×</button></Hint>
        </div>
        <Switch label={t('settings.custom.enable', { name })} checked={step.enabled} onChange={(v) => onChange((s) => { s.enabled = v })} />
      </TipRow>
      {open && (
        <div className="custom-editor">
          <CustomStepFields step={step} at={at} errorFor={errorFor} skillOptions={skillOptions} onChange={onChange} onMoved={onMoved} focusStage />
        </div>
      )}
    </div>
  )
}

/** A skill's name: the last folder of its profile path (`skills/review` → `review`). */
const skillNameOf = (path: string) => path.replace(/\/+$/, '').split('/').at(-1) ?? path

/** Fields shared by the add form and the inline editor. */
function CustomStepFields({ step, at, errorFor, skillOptions, onChange, onMoved, focusStage }: {
  step: CustomStep
  at: string
  errorFor: ErrorFor
  skillOptions: SkillOption[]
  onChange: (fn: (s: CustomStep) => void) => void
  /** The step moved to another stage (inline editor only): that stage opens and the editor stays open. */
  onMoved?: (to: Stage) => void
  focusStage?: boolean
}) {
  const { t } = useTranslation()
  const ids = { name: useId(), stage: useId(), after: useId(), kind: useId(), model: useId(), prompt: useId(), run: useId(), description: useId() }
  const err = (field: string) => errorFor(`${at}.${field}`)
  return (
    <div className="stack">
      <div className="grid-2">
        <div className="field">
          <label htmlFor={ids.name}>{t('settings.custom.name')}</label>
          <input id={ids.name} className="input sm mono" value={step.name} placeholder="api-contract-check" aria-invalid={!!err('name')} onChange={(e) => onChange((s) => { s.name = e.target.value })} />
          {err('name') && <span className="field-error">{err('name')}</span>}
        </div>
        <div className="field">
          <label htmlFor={ids.kind}>{t('settings.custom.type')}</label>
          {/* A command runs no agent, so it takes no skills. */}
          <select id={ids.kind} className="select sm" value={step.kind}
            onChange={(e) => onChange((s) => { s.kind = e.target.value as CustomStep['kind']; if (s.kind === 'command') s.skills = [] })}>
            <option value="agent">{t('settings.custom.agent')}</option>
            <option value="command">{t('settings.custom.command')}</option>
          </select>
        </div>
        <div className="field">
          <label htmlFor={ids.stage}>{t('settings.addForm.stage')}</label>
          <select id={ids.stage} className="select sm" value={step.stage}
            // Another stage means another anchor: the step goes to the end of the new stage.
            onChange={(e) => { const to = e.target.value as Stage; if (onMoved) pendingFocus.add(step.id); onChange((s) => { s.stage = to; s.after = anchorsOf(to).at(-1)! }); onMoved?.(to) }}
            // After a move the editor remounts in the new stage; focus returns to this select there.
            ref={(el) => { if (el && focusStage && pendingFocus.has(step.id)) { pendingFocus.delete(step.id); el.focus() } }}>
            {STAGES.map((st) => <option key={st} value={st}>{t(`settings.stages.${st}.title`)}</option>)}
          </select>
        </div>
        <div className="field">
          <label htmlFor={ids.after}>{t('settings.custom.after')}</label>
          <select id={ids.after} className="select sm" value={step.after} aria-invalid={!!err('after')} onChange={(e) => onChange((s) => { s.after = e.target.value as StepKind })}>
            {anchorsOf(step.stage).map((k) => <option key={k} value={k}>{anchorLabel(k)}</option>)}
          </select>
          {err('after') && <span className="field-error">{err('after')}</span>}
        </div>
      </div>
      <div className="field">
        <label htmlFor={ids.description}>{t('settings.custom.description')}</label>
        <input id={ids.description} className="input sm" maxLength={200} value={step.description ?? ''} placeholder={t('settings.custom.descriptionPlaceholder')}
          onChange={(e) => onChange((s) => { s.description = e.target.value || undefined })} />
      </div>
      {step.kind === 'agent' ? (
        <div className="grid-2">
          <div className="field">
            <label htmlFor={ids.model}>{t('settings.custom.model')}</label>
            <select id={ids.model} className="select sm" value={step.model ?? 'sonnet-5.5'} onChange={(e) => onChange((s) => { s.model = e.target.value })}>
              {MODELS.map((m) => <option key={m} value={m}>{m}</option>)}
            </select>
          </div>
          <div className="field">
            <label htmlFor={ids.prompt}>{t('settings.custom.prompt')}</label>
            <input id={ids.prompt} className="input sm mono" value={step.prompt ?? ''} placeholder="prompts/api-contract.md" aria-invalid={!!err('prompt')} onChange={(e) => onChange((s) => { s.prompt = e.target.value })} />
            {err('prompt') && <span className="field-error">{err('prompt')}</span>}
          </div>
          <SkillChoice step={step} options={skillOptions} onChange={onChange} />
        </div>
      ) : (
        <div className="field">
          <label htmlFor={ids.run}>{t('settings.custom.run')}</label>
          <input id={ids.run} className="input sm mono" value={step.run ?? ''} placeholder="hooks/check-migrations.sh" aria-invalid={!!err('run')} onChange={(e) => onChange((s) => { s.run = e.target.value })} />
          {err('run') && <span className="field-error">{err('run')}</span>}
        </div>
      )}
    </div>
  )
}

/**
 * The project skills an agent step loads (T-046): the same `skills[].steps` the Skills and files tab ticks. A skill bound
 * to the step that is no longer offered stays listed, so it can be unbound.
 */
function SkillChoice({ step, options, onChange }: { step: CustomStep; options: SkillOption[]; onChange: (fn: (s: CustomStep) => void) => void }) {
  const { t } = useTranslation()
  const bound = step.skills ?? []
  const choices = [
    ...options,
    ...bound.filter((path) => !options.some((o) => o.path === path)).map((path): SkillOption => ({ path, name: skillNameOf(path), allowedTools: false })),
  ]
  const codex = (step.model ?? '').startsWith('gpt-')
  const name = step.name || t('settings.custom.unnamed')
  const toggle = (path: string) => onChange((s) => {
    const list = s.skills ?? []
    s.skills = list.includes(path) ? list.filter((p) => p !== path) : [...list, path]
  })
  return (
    <fieldset className="field custom-skills" aria-label={t('settings.custom.skillsOf', { name })}>
      <legend className="label">{t('settings.custom.skills')}</legend>
      {choices.length === 0 ? (
        <span className="faint">{t('settings.custom.skillsEmpty')} <Link to="?tab=files">{t('settings.custom.skillsLink')}</Link></span>
      ) : (
        <div className="row wrap">
          {choices.map((o) => {
            // Two skills of one name are told apart by their path.
            const label = choices.some((x) => x !== o && x.name === o.name) ? o.path : o.name
            const box = (
              <label className="row custom-skill">
                <input type="checkbox" checked={bound.includes(o.path)} onChange={() => toggle(o.path)} />
                <span className="mono">{label}</span>
                {codex && o.allowedTools && <span className="chip human">{t('settings.custom.skillsCodex')}</span>}
              </label>
            )
            return o.description ? <Hint key={o.path} text={o.description}>{box}</Hint> : <span key={o.path}>{box}</span>
          })}
        </div>
      )}
    </fieldset>
  )
}

/** A new step is validated against the whole profile before it joins the list, so it never lands half-filled. */
function AddStepForm({ profile, onAdd, onCancel }: { profile: Profile; onAdd: (step: CustomStep) => void; onCancel: () => void }) {
  const { t } = useTranslation()
  const api = useApi()
  const [step, setStep] = useState<CustomStep>(() => ({
    id: `cs-${Date.now()}`, name: '', kind: 'agent', stage: 'production', after: 'implement', model: 'sonnet-5.5', prompt: '', enabled: true,
  }))
  // Errors are stored per field (`new.name`), not per array index: the list may change while the form is open.
  const [errors, setErrors] = useState<ReturnType<typeof api.validateProfile> | null>(null)
  const at = 'new'
  const validate = (candidate: CustomStep) => {
    const index = `customSteps[${profile.customSteps.length}].`
    return api.validateProfile({ ...profile, customSteps: [...profile.customSteps, candidate] })
      .filter((e) => e.path.startsWith(index))
      .map((e) => ({ ...e, path: `${at}.${e.path.slice(index.length)}` }))
  }
  const errorFor: ErrorFor = (path) => {
    const e = errors?.find((x) => x.path === path)
    return e ? validationText(e) : undefined
  }
  const change = (fn: (s: CustomStep) => void) => {
    const next = structuredClone(step)
    fn(next)
    setStep(next)
    if (errors) setErrors(validate(next)) // after the first attempt errors follow the input
  }
  const submit = () => {
    const found = validate(step)
    setErrors(found)
    if (found.length === 0) onAdd(step)
  }
  return (
    <form className="card add-step" aria-label={t('settings.addForm.title')} onSubmit={(e) => { e.preventDefault(); submit() }}>
      <div className="card-head">{t('settings.addForm.title')} <span className="spacer faint">{t('settings.addForm.hint')}</span></div>
      <div className="card-body stack">
        <CustomStepFields step={step} at={at} errorFor={errorFor} skillOptions={profile.skillOptions ?? []} onChange={change} />
        <div className="row">
          <button className="btn primary" type="submit">{t('settings.addForm.add')}</button>
          <button className="btn ghost" type="button" onClick={onCancel}>{t('settings.addForm.cancel')}</button>
        </div>
      </div>
    </form>
  )
}

/**
 * Acceptance gates: test gates can be switched off, security gates are mandatory; thresholds sit next to their gate.
 * A security gate says what it looks for, when it blocks and how the latest readiness check found it (T-039).
 */
function AcceptanceGates({ profile, errorFor, update }: { profile: Profile; errorFor: ErrorFor; update: Update }) {
  const { t } = useTranslation()
  const checkQ = useQuery((a) => a.getProjectCheck(profile.projectId), [profile.projectId])
  const check = checkQ.data?.projectId === profile.projectId ? checkQ.data : undefined
  const now = useNow(30_000)
  const details: Details = {
    check, now, forbiddenPaths: profile.forbiddenPaths ?? [], errorFor,
    onPathsChange: (fn) => update((p) => { const list = [...(p.forbiddenPaths ?? [])]; fn(list); p.forbiddenPaths = list }),
  }
  return (
    <div className="gates">
      <div className="gates-note">{t('settings.gates.evidence')}</div>
      {(['tests', 'security'] as const).map((group) => (
        <div key={group} className="gate-group" role="group" aria-label={t(`settings.gates.${group}.title`)}>
          <div className="gate-group-head">
            <span className="gate-group-title">{t(`settings.gates.${group}.title`)}</span>
            <span className="faint">{t(`settings.gates.${group}.hint`)}</span>
          </div>
          {profile.gates.map((gate, index) => gate.group === group && (
            <GateRow key={gate.kind} gate={gate} index={index} profile={profile} errorFor={errorFor} update={update}
              details={group === 'security' ? details : undefined} />
          ))}
        </div>
      ))}
      <div className="gate-group" role="group" aria-label={t('settings.gates.verdict.title')}>
        <div className="gate-group-head"><span className="gate-group-title">{t('settings.gates.verdict.title')}</span></div>
        <ul className="verdict">
          <li>{t('settings.gates.verdict.failed', { fixes: profile.thresholds.maxFixes })}</li>
          <li>{t('settings.gates.verdict.green')}</li>
          <li>{t('settings.gates.verdict.human')}</li>
        </ul>
      </div>
    </div>
  )
}

/** What a gate row shows under itself: the readiness check and the forbidden paths of the profile. */
type Details = Omit<Parameters<typeof GateDetails>[0], 'gate'>

function GateRow({ gate, index, profile, errorFor, update, details }: {
  gate: GateSetting; index: number; profile: Profile; errorFor: ErrorFor; update: Update; details?: Details
}) {
  const { t } = useTranslation()
  const name = gateText(gate.kind, 'kind')
  const threshold = gate.kind === 'mutation' ? 'mutation' : gate.kind === 'coverage' ? 'coverage' : null
  const thresholdError = threshold ? errorFor(`thresholds.${threshold}`) : undefined
  const cells = (
    <>
      <div className="row">
        <span className={gate.model ? 'chip codex' : 'chip tool'}><span className="dot" />{name}</span>
        {gate.mandatory && <span className="lock">{t('settings.gates.mandatory')}</span>}
      </div>
      {threshold ? (
        <div className="threshold">
          <input className="input sm" type="number" min={0} max={100} aria-label={t(`settings.thresholds.${threshold}`)} aria-invalid={!!thresholdError}
            value={Number.isFinite(profile.thresholds[threshold]) ? profile.thresholds[threshold] : ''} disabled={!gate.enabled}
            onChange={(e) => update((p) => { p.thresholds[threshold] = e.target.value === '' ? Number.NaN : Number(e.target.value) })} />
          <span className="faint">%</span>
          {thresholdError && <span className="field-error">{thresholdError}</span>}
        </div>
      ) : gate.model ? (
        <select className="select sm" aria-label={t('settings.gates.model', { gate: name })} value={gate.model} onChange={(e) => update((p) => { p.gates[index]!.model = e.target.value })}>
          {MODELS.map((m) => <option key={m} value={m}>{m}</option>)}
        </select>
      ) : gate.kind === 'policies' && details ? (
        <span className={details.forbiddenPaths.length === 0 ? 'gate-count warn' : 'gate-count faint'}>
          {t('settings.gates.forbidden.count', { count: details.forbiddenPaths.length })}
        </span>
      ) : <span />}
      <Switch label={t('settings.gates.enable', { gate: name })} checked={gate.enabled} disabled={gate.mandatory} onChange={(v) => update((p) => { p.gates[index]!.enabled = v })} />
    </>
  )
  // A security gate explains itself in full under the row, so it needs no tooltip.
  if (details) {
    return (
      <div className="gate-item" role="group" aria-label={name}>
        <div className="gate-row">{cells}</div>
        <GateDetails gate={gate} {...details} />
      </div>
    )
  }
  return <TipRow className="gate-row" text={gateText(gate.kind, 'info')}>{cells}</TipRow>
}

/** Release: publish the PR, then merge it automatically or leave it for a human, per the profile. */
function ReleaseSettings({ profile, reviewerErrors, branchError, update }: {
  profile: Profile; reviewerErrors: string[]; branchError: string | undefined; update: Update
}) {
  const { t } = useTranslation()
  const branchId = useId()
  const merge = profile.release.merge
  const publishOn = profile.steps.find((x) => x.kind === 'publish')?.enabled ?? true
  return (
    <div className="gates">
      <div className="gates-note">{publishOn ? t('settings.release.publishHint') : t('settings.release.publishOff')}</div>
      <fieldset className="release-grid" disabled={!publishOn}>
        <fieldset className="field">
          <legend className="label">{t('settings.release.afterAcceptance')}</legend>
          <div className="segmented radio-segmented" aria-label={t('settings.release.policy')}>
            {(['pr_only', 'auto_merge'] as const).map((value) => (
              <label key={value} className={merge === value ? 'active' : ''}>
                <input type="radio" name="release-policy" className="sr-only" checked={merge === value} onChange={() => update((p) => { p.release.merge = value })} />
                {value === 'pr_only' ? t('settings.release.prOnly') : t('settings.release.autoMerge')}
              </label>
            ))}
          </div>
        </fieldset>
        <ReviewersField value={profile.release.reviewers} errors={reviewerErrors} onChange={(list) => update((p) => { p.release.reviewers = list })} />
      </fieldset>
      {/* The task branch is named the same with Publish PR off: the task then ends with that branch pushed. */}
      <div className="field">
        <label htmlFor={branchId}>{t('settings.release.branch')}</label>
        <input id={branchId} className="input sm mono" value={profile.release.branch ?? DEFAULT_BRANCH_TEMPLATE} aria-invalid={!!branchError}
          onChange={(e) => update((p) => { p.release.branch = e.target.value })} />
        {branchError ? <span className="field-error">{branchError}</span> : <span className="hint">{t('settings.release.branchHint')}</span>}
      </div>
      <div className="faint">{t('settings.release.outcome')}</div>
    </div>
  )
}

/** Keeps the raw text while typing (a trailing comma survives); the parsed list reaches the draft on every keystroke. */
function ReviewersField({ value, errors, onChange }: { value: string[]; errors: string[]; onChange: (list: string[]) => void }) {
  const { t } = useTranslation()
  const id = useId()
  const [text, setText] = useState<string | null>(null)
  const parse = (raw: string) => raw.split(',').map((x) => x.trim()).filter(Boolean)
  const commit = () => setText(null)
  return (
    <div className="field">
      <label htmlFor={id}>{t('settings.release.reviewers')}</label>
      <input id={id} className="input sm" value={text ?? value.join(', ')} aria-invalid={errors.length > 0}
        onChange={(e) => { setText(e.target.value); onChange(parse(e.target.value)) }} onBlur={commit} onKeyDown={(e) => { if (e.key === 'Enter') commit() }} />
      {errors.map((m) => <span key={m} className="field-error">{m}</span>)}
    </div>
  )
}
