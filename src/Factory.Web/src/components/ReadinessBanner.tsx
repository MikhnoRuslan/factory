import { useTranslation } from 'react-i18next'
import { Link } from 'react-router-dom'
import { useQuery } from '../api/context'
import { checkNeedsAttention } from '../domain/readiness'

/**
 * A warning on the project and new-task pages when the project's readiness check (T-035) found what will not work,
 * could not run, or is older than the profile; links to the check in the settings.
 */
export function ReadinessBanner({ projectId }: { projectId: string }) {
  const { t } = useTranslation()
  const checkQ = useQuery((a) => a.getProjectCheck(projectId), [projectId])
  const check = checkQ.data?.projectId === projectId ? checkQ.data : undefined
  const attention = checkNeedsAttention(check)
  if (!attention) return null
  return (
    <div className={`banner ${attention === 'failed' ? 'stop' : 'warn'}`} role="status" style={{ marginBottom: 12 }}>
      <div className="grow">{attention === 'failed' ? t('readiness.banner.failed') : t('readiness.banner.stale')}</div>
      <div className="actions">
        <Link className="btn" to={`/projects/${projectId}/settings#readiness`}>{t('readiness.banner.open')}</Link>
      </div>
    </div>
  )
}
