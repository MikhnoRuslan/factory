import { useState } from 'react'
import { useNavigate, useSearchParams } from 'react-router-dom'
import { useApi, useQuery } from '../api/context'
import { usePageTitle } from '../hooks/usePageTitle'
import { useToast } from '../components/toast-context'
import { Loading } from '../components/ui'

/** Manual task: text first; refinement questions and plan approval then happen on the task page. */
export function NewTaskPage() {
  usePageTitle('Новая задача')
  const api = useApi()
  const toast = useToast()
  const navigate = useNavigate()
  const [params] = useSearchParams()
  const projectsQ = useQuery((a) => a.listProjects())
  const [projectId, setProjectId] = useState(params.get('project') ?? '')
  const [title, setTitle] = useState('')
  const [description, setDescription] = useState('')
  const [touched, setTouched] = useState(false)
  const [busy, setBusy] = useState(false)

  if (!projectsQ.data) return <main className="main"><Loading /></main>
  // An unknown ?project= value falls back to the first project instead of creating an orphan task.
  const project = projectsQ.data.some((p) => p.id === projectId) ? projectId : projectsQ.data[0]?.id ?? ''
  const errors = {
    title: title.trim().length < 5 ? 'Название — минимум 5 символов' : undefined,
    description: description.trim().length < 20 ? 'Опишите задачу подробнее — минимум 20 символов' : undefined,
  }
  const valid = !errors.title && !errors.description && !!project

  return (
    <main className="main">
      <form
        className="stack"
        style={{ maxWidth: 720 }}
        onSubmit={async (e) => {
          e.preventDefault()
          setTouched(true)
          if (!valid) return
          setBusy(true)
          try {
            const task = await api.createTask({ projectId: project, title, description })
            toast(`Задача ${task.id} создана, агент изучает её`)
            navigate(`/tasks/${task.id}`)
          } finally {
            setBusy(false)
          }
        }}
      >
        <div className="page-head" style={{ marginBottom: 0 }}><h1>Новая задача</h1></div>
        <div className="subtitle">Опишите задачу обычным текстом. Агент задаст уточняющие вопросы, затем покажет план на утверждение.</div>

        <div className="field">
          <label htmlFor="project">Проект</label>
          <select id="project" className="select" value={project} onChange={(e) => setProjectId(e.target.value)}>
            {projectsQ.data.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}
          </select>
        </div>
        <div className="field">
          <label htmlFor="title">Название</label>
          <input id="title" className="input" value={title} onChange={(e) => setTitle(e.target.value)} placeholder="Например: Экспорт заказов в CSV" aria-invalid={touched && !!errors.title} autoFocus />
          {touched && errors.title && <span className="field-error">{errors.title}</span>}
        </div>
        <div className="field">
          <label htmlFor="description">Что нужно сделать</label>
          <textarea id="description" className="textarea" style={{ minHeight: 180 }} value={description} onChange={(e) => setDescription(e.target.value)}
            placeholder="Что должно получиться, ограничения, ссылки на похожий код. Можно коротко — агент уточнит." aria-invalid={touched && !!errors.description} />
          {touched && errors.description && <span className="field-error">{errors.description}</span>}
          <span className="hint">Дальше: Refinement (вопросы) → Planning (Claude + альтернатива Codex) → ваше утверждение → реализация.</span>
        </div>
        <div className="row">
          <button className="btn primary lg" type="submit" disabled={busy}>Создать задачу</button>
          <button className="btn ghost" type="button" onClick={() => navigate(-1)}>Отмена</button>
        </div>
      </form>
    </main>
  )
}
