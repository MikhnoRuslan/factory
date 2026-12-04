import { useId, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { Link } from 'react-router-dom'
import { useApi, useQuery } from '../../api/context'
import { FactoryApiError } from '../../api/errors'
import type { NotificationRecord, ProjectNotifications } from '../../api/types'
import { useToast } from '../../components/toast-context'
import { Chip, ErrorBox, Loading } from '../../components/ui'
import { formatTime } from '../../domain/format'
import { normalizeRecipients, parseRecipients } from '../../domain/notifications'
import { errorText } from '../../i18n'

const TONE = { pending: 'neutral', sent: 'done', failed: 'failed', skipped: 'neutral' } as const

/**
 * Who gets the project's mail when a task waits for a human (T-014), and how the latest mails went. The addresses are
 * kept by the factory, not in the profile, so they are saved on their own.
 */
export function NotificationsCard({ projectId }: { projectId: string }) {
  const { t } = useTranslation()
  const api = useApi()
  const toast = useToast()
  const fieldId = useId()
  const query = useQuery((a) => a.getProjectNotifications(projectId), [projectId])
  // Unsaved edits of the list; without them the field shows what is stored.
  const [draft, setDraft] = useState<string | null>(null)
  // What the save answered, shown until the query loads something newer than what it had then.
  const [saved, setSaved] = useState<{ over?: ProjectNotifications; view: ProjectNotifications } | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<unknown>(null)

  if (query.error) return <div className="card"><div className="card-body"><ErrorBox error={query.error} /></div></div>
  if (!query.data) return <div className="card"><div className="card-body"><Loading /></div></div>
  const view = saved && saved.over === query.data ? saved.view : query.data
  const stored = view.recipients.map((r) => r.address).join('\n')
  const text = draft ?? stored
  const dirty = draft !== null && draft !== stored

  const save = async () => {
    const result = normalizeRecipients(parseRecipients(text))
    if ('code' in result) {
      setError(new FactoryApiError(result.code, result.code === 'recipient_invalid' ? { address: result.address } : {}))
      return
    }
    setBusy(true)
    setError(null)
    try {
      setSaved({ over: query.data, view: await api.saveNotificationRecipients(projectId, result.addresses) })
      setDraft(null)
      query.reload()
      toast.success(t('settings.notifications.saved'))
    } catch (e) {
      setError(e)
    } finally {
      setBusy(false)
    }
  }

  return (
    <div className="card" id="notifications">
      <div className="card-head">
        <span className="grow">{t('settings.notifications.title')}</span>
        <button className="btn" disabled={!dirty || busy} onClick={() => { setDraft(null); setError(null) }}>{t('settings.reset')}</button>
        <button className="btn primary" disabled={!dirty || busy} onClick={() => void save()}>{t('settings.save')}</button>
      </div>
      <div className="card-body stack">
        <p className="muted" style={{ margin: 0, fontSize: 12 }}>
          {view.enabled ? t('settings.notifications.on', { sender: view.sender ?? '' }) : t('settings.notifications.off')}
        </p>
        {error !== null && <div className="error-box" role="alert">{errorText(error)}</div>}
        <div className="field">
          <label htmlFor={fieldId}>{t('settings.notifications.recipients')}</label>
          <textarea id={fieldId} className="input mono" rows={3} value={text} spellCheck={false} disabled={busy}
            placeholder={t('settings.notifications.placeholder')} onChange={(e) => setDraft(e.target.value)} />
          <span className="hint">
            {t('settings.notifications.hint')}{' '}
            {view.fallback.length > 0
              ? t('settings.notifications.fallback', { list: view.fallback.join(', ') })
              : t('settings.notifications.noFallback')}
            {view.notifyTaskAuthor && <> {t('settings.notifications.author')}</>}
          </span>
        </div>
        <div className="field">
          <span className="label">{t('settings.notifications.recent')}</span>
          {view.recent.length === 0
            ? <div className="faint">{t('settings.notifications.none')}</div>
            : <ul className="notification-list">{view.recent.map((n) => <NotificationRow key={n.id} notification={n} />)}</ul>}
        </div>
      </div>
    </div>
  )
}

function NotificationRow({ notification: n }: { notification: NotificationRecord }) {
  const { t } = useTranslation()
  const detail = n.status === 'skipped' && n.reason
    ? t(`settings.notifications.reason.${n.reason}`)
    : n.status === 'failed' || (n.status === 'pending' && n.error)
      ? n.error ?? ''
      : n.recipients.length > 0 ? t('settings.notifications.sentTo', { list: n.recipients.join(', ') }) : ''
  return (
    <li className="notification-row">
      <div className="row">
        <Chip tone={TONE[n.status]}>{t(`settings.notifications.status.${n.status}`)}</Chip>
        <Link className="grow notification-task" to={`/tasks/${n.taskId}`}>{n.taskTitle}</Link>
        <span className="faint">{t(`settings.notifications.kind.${n.kind}`)} · {formatTime(n.finishedAt ?? n.createdAt)}</span>
      </div>
      {(detail || n.attempts > 1) && (
        <div className={n.status === 'failed' ? 'field-error' : 'faint'}>
          {detail}{n.attempts > 1 ? ` · ${t('settings.notifications.attempts', { count: n.attempts })}` : ''}
        </div>
      )}
    </li>
  )
}
