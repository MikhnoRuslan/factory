import { useId, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { useNavigate } from 'react-router-dom'
import { useApi } from '../../api/context'
import type { ProjectId } from '../../api/types'
import { useToast } from '../../components/toast-context'
import { errorText } from '../../i18n'

/**
 * Deletes the project from the factory only: its repository, branches and pull requests stay. The name is typed to
 * confirm, since tasks, memory and stored files go with it.
 */
export function DeleteProjectCard({ projectId, name }: { projectId: ProjectId; name: string }) {
  const { t } = useTranslation()
  const api = useApi()
  const toast = useToast()
  const navigate = useNavigate()
  const inputId = useId()
  const [confirming, setConfirming] = useState(false)
  const [typed, setTyped] = useState('')
  const [busy, setBusy] = useState(false)

  const remove = async () => {
    setBusy(true)
    try {
      await api.deleteProject(projectId)
    } catch (e) {
      toast.error(errorText(e))
      setBusy(false)
      return
    }
    toast.success(t('settings.delete.done', { name }))
    navigate('/')
  }

  return (
    <div className="card danger-zone" id="delete-project">
      <div className="card-head">{t('settings.delete.title')}</div>
      <div className="card-body stack">
        <div className="muted">{t('settings.delete.description')}</div>
        {!confirming ? (
          <div>
            <button className="btn danger" onClick={() => setConfirming(true)}>{t('settings.delete.start')}</button>
          </div>
        ) : (
          <>
            <div className="field">
              <label htmlFor={inputId}>{t('settings.delete.confirmLabel', { name })}</label>
              <input id={inputId} className="input" value={typed} autoFocus autoComplete="off" spellCheck={false}
                onChange={(e) => setTyped(e.target.value)}
                onKeyDown={(e) => { if (e.key === 'Enter' && typed.trim() === name && !busy) void remove() }} />
            </div>
            <div className="danger-actions">
              <button className="btn" disabled={busy} onClick={() => { setConfirming(false); setTyped('') }}>{t('settings.delete.cancel')}</button>
              <button className="btn danger" disabled={typed.trim() !== name || busy} onClick={() => void remove()}>{t('settings.delete.confirm')}</button>
            </div>
          </>
        )}
      </div>
    </div>
  )
}
