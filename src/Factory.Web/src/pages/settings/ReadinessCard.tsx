import { useEffect, useRef, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { useLocation } from 'react-router-dom'
import { useApi, useQuery } from '../../api/context'
import type { ProjectCheck, ReadinessItem, ReadinessStatus } from '../../api/types'
import { useToast } from '../../components/toast-context'
import { Hint } from '../../components/Tooltip'
import { ErrorBox, Loading } from '../../components/ui'
import { groupItems, splitKey } from '../../domain/readiness'
import { formatAgoPhrase } from '../../domain/format'
import { useNow } from '../../hooks/useNow'
import i18n, { errorText } from '../../i18n'
import { readiness as enReadiness } from '../../i18n/locales/en/readiness'

type KeyLabel = keyof typeof enReadiness.keys
type Code = keyof typeof enReadiness.codes

const MARK: Record<ReadinessStatus, string> = { ok: '✓', warning: '⚠', failed: '✗', off: '–' }

/** What was checked: `gate.unit` → "Unit"; an unknown key is shown as it is. */
function itemLabel(key: string): { label: string; subject?: string } {
  const { kind, subject } = splitKey(key)
  const name = kind.replaceAll('.', '_')
  return { label: name in enReadiness.keys ? i18n.t(`readiness.keys.${name as KeyLabel}`) : kind, subject }
}

/** How it came out, worded from the code and its parameters; an unknown code is shown as it is. */
function itemText(item: ReadinessItem): string {
  // The parameters differ per code: the typed overloads cannot follow a key picked at run time.
  const translate = i18n.t as unknown as (key: string, params: Record<string, string>) => string
  return item.code in enReadiness.codes ? translate(`readiness.codes.${item.code as Code}`, { ...item.params }) : item.code
}

/**
 * The readiness check on the settings screen (T-035): what the factory needs for this project, item by item, with the
 * output of what failed and a one-click fix where the factory knows one. Reloads on `project_checked`.
 */
export function ReadinessCard({ projectId }: { projectId: string }) {
  const { t } = useTranslation()
  const api = useApi()
  const toast = useToast()
  const now = useNow(30_000)
  const checkQ = useQuery((a) => a.getProjectCheck(projectId), [projectId])
  const [busy, setBusy] = useState(false)
  const ref = useRef<HTMLDivElement>(null)
  const location = useLocation()
  const loaded = !!checkQ.data
  useEffect(() => {
    if (loaded && location.hash === '#readiness') ref.current?.scrollIntoView({ block: 'start' })
  }, [loaded, location.hash])

  const act = async (fn: () => Promise<unknown>, done: string) => {
    setBusy(true)
    try {
      await fn()
      toast.success(done)
    } catch (e) {
      toast.error(errorText(e))
    } finally {
      setBusy(false)
    }
  }

  const check = checkQ.data?.projectId === projectId ? checkQ.data : undefined
  const pending = check?.status === 'requested' || check?.status === 'running'
  return (
    <div className="card" id="readiness" ref={ref}>
      <div className="card-head">
        {t('readiness.title')}
        {check && <span className={`readiness-state ${stateTone(check)}`}>{stateText(check)}</span>}
        <span className="grow" />
        <button className="btn" disabled={busy || pending || !check}
          onClick={() => act(() => api.runProjectCheck(projectId), t('readiness.started'))}>
          {check && check.status !== 'none' ? t('readiness.rerun') : t('readiness.run')}
        </button>
      </div>
      <div className="card-body stack">
        {checkQ.error && <ErrorBox error={checkQ.error} />}
        {!check && !checkQ.error && <Loading />}
        {check && (
          <>
            <div className="muted">{t('readiness.intro')}</div>
            {check.finishedAt != null && check.profileVersion != null && (
              <div className="faint">
                {t('readiness.summary', { version: check.profileVersion, commit: (check.commit ?? '').slice(0, 12), ago: formatAgoPhrase(check.finishedAt, now) })}
              </div>
            )}
            {check.stale && (
              <div className="banner warn">
                <div className="grow">{t('readiness.stale', { checked: check.profileVersion ?? 0, current: check.currentVersion })}</div>
              </div>
            )}
            {check.status === 'failed' && check.error && <div className="error-box" role="alert">{t('readiness.state.error', { error: check.error })}</div>}
            {groupItems(check.items).map(({ group, items }) => (
              <section key={group} className="readiness-group" aria-label={t(`readiness.groups.${group}`)}>
                <div className="readiness-group-head">{t(`readiness.groups.${group}`)}</div>
                {items.map((item) => (
                  <Row key={item.key} item={item} busy={busy}
                    onFix={() => act(() => api.applyReadinessFix(projectId, item.key), t('readiness.fixed'))} />
                ))}
              </section>
            ))}
          </>
        )}
      </div>
    </div>
  )
}

function Row({ item, busy, onFix }: { item: ReadinessItem; busy: boolean; onFix: () => void }) {
  const { t } = useTranslation()
  const [open, setOpen] = useState(false)
  const { label, subject } = itemLabel(item.key)
  return (
    <>
      <div className={`readiness-row ${item.status}`}>
        <span className="readiness-mark" aria-label={t(`readiness.status.${item.status}`)}>{MARK[item.status]}</span>
        <span className="readiness-name">
          {label}
          {subject && <span className="mono faint"> {subject}</span>}
        </span>
        <span className="readiness-text">{item.status === 'off' ? t('readiness.status.off') : itemText(item)}</span>
        <span className="readiness-actions">
          {item.output && (
            <button className="btn sm ghost" aria-expanded={open} onClick={() => setOpen((v) => !v)}>
              {open ? t('readiness.hideOutput') : t('readiness.showOutput')}
            </button>
          )}
          {item.fix && (
            <Hint text={t('readiness.fixHint', { path: item.fix.path })} align="end">
              <button className="btn sm primary" disabled={busy} onClick={onFix}>{t('readiness.fix')}</button>
            </Hint>
          )}
        </span>
      </div>
      {open && item.output && <pre className="readiness-output">{item.output}</pre>}
    </>
  )
}

function stateTone(check: ProjectCheck) {
  if (check.status === 'failed') return 'failed'
  if (check.status === 'done') return check.verdict ?? 'ok'
  return 'pending'
}

function stateText(check: ProjectCheck) {
  switch (check.status) {
    case 'none': return i18n.t('readiness.state.none')
    case 'requested': return i18n.t('readiness.state.requested')
    case 'running': return i18n.t('readiness.state.running')
    case 'failed': return i18n.t('readiness.state.failed')
    case 'done': return i18n.t(`readiness.state.${check.verdict ?? 'ok'}`)
  }
}
