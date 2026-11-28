import { useTranslation } from 'react-i18next'
import { Link } from 'react-router-dom'
import { useQuery } from '../api/context'
import type { Project } from '../api/types'
import { needsReview } from '../domain/memory'

/** Inbox block: projects whose memory has proposals or lint flags waiting for a human (ADR-0018). */
export function MemoryReviewList({ projects }: { projects: Project[] }) {
  const { t } = useTranslation()
  const ids = projects.map((p) => p.id).join(',')
  const countsQ = useQuery(
    (a) => Promise.all(projects.map(async (p) => ({ project: p, count: (await a.listMemory(p.id)).filter(needsReview).length }))),
    [ids],
  )
  const rows = (countsQ.data ?? []).filter((r) => r.count > 0)
  if (rows.length === 0) return null
  return (
    <section className="memory-review" aria-label={t('memory.inbox.title')}>
      <div className="label">{t('memory.inbox.title')}</div>
      {rows.map(({ project, count }) => (
        <Link key={project.id} className="memory-review-item" to={`/projects/${project.id}/memory`}>
          <span className="project-dot" style={{ background: project.color }} aria-hidden />
          {t('memory.inbox.item', { project: project.name, count })}
        </Link>
      ))}
    </section>
  )
}
