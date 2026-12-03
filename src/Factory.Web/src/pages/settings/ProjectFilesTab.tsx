import { useId, useRef, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { useApi, useQuery } from '../../api/context'
import type { FileChange, FileIssue, FilesImportInput, FilesImportPreview, FilesSaveResult, FilesSkill, FilesSource, Profile, ProjectFiles } from '../../api/types'
import { DiffView } from '../../components/DiffView'
import { Hint } from '../../components/Tooltip'
import { useToast } from '../../components/toast-context'
import { Chip, ErrorBox, Loading } from '../../components/ui'
import { formatBytes, toBase64 } from '../../domain/projectFiles'
import { formatTime } from '../../domain/format'
import { errorText, validationText } from '../../i18n'

const SOURCES: FilesSource[] = ['repo', 'factory']

/** A file opened in the editor: its text, or only its size when it is binary. */
interface OpenFile {
  path: string
  binary: boolean
  size: number
  text: string
  /** The version the text was loaded from: a save goes on top of it, so a change made meanwhile is refused. */
  version: number
}

/**
 * Skills and files the factory stores for a project (T-036): the source switch, skills with their steps, the file list
 * with a text editor, zip import with a preview, export and the version history.
 */
export function ProjectFilesTab({ projectId, profile }: { projectId: string; profile: Profile }) {
  const { t } = useTranslation()
  const api = useApi()
  const toast = useToast()
  const filesQ = useQuery((a) => a.getProjectFiles(projectId), [projectId])
  const versionsQ = useQuery((a) => a.listFilesVersions(projectId), [projectId])
  const [open, setOpen] = useState<OpenFile | null>(null)
  const [refused, setRefused] = useState<FileIssue[]>([])
  const [preview, setPreview] = useState<{ input: FilesImportInput; result: FilesImportPreview } | null>(null)
  const [newPath, setNewPath] = useState('')
  const [serverPath, setServerPath] = useState('')
  const [history, setHistory] = useState<{ version: number; changes: FileChange[] } | null>(null)
  const zipInput = useRef<HTMLInputElement>(null)
  const uploadInput = useRef<HTMLInputElement>(null)
  const uploadPath = useRef('')
  const ids = { newPath: useId(), serverPath: useId(), editor: useId() }

  if (filesQ.error) return <ErrorBox error={filesQ.error} />
  const data = filesQ.data?.projectId === projectId ? filesQ.data : undefined
  if (!data) return <Loading />
  const base = data.version?.number ?? 0
  const issueText = (issue: FileIssue) => t(`settings.files.issues.codes.${issue.code}`, issue.params ?? {})
  const reload = () => { filesQ.reload(); versionsQ.reload() }

  const attempt = async (work: () => Promise<void>) => {
    try {
      await work()
    } catch (e) {
      toast.error(errorText(e))
    }
  }

  /** A saved version reloads the tab; a refused one shows why. */
  const saved = (result: FilesSaveResult, message: (n: number) => string) => {
    if (result.issues) {
      setRefused(result.issues)
      toast.error(t('settings.files.issues.notSaved'))
      return false
    }
    setRefused([])
    toast.success(message(result.version.number))
    reload()
    return true
  }

  const previewImport = (input: FilesImportInput) => attempt(async () => {
    setPreview({ input, result: await api.importFiles(projectId, { ...input, apply: false }) })
  })

  const importZip = async (file: File) => previewImport({ baseVersion: base, apply: false, zip: toBase64(new Uint8Array(await file.arrayBuffer())) })

  const applyImport = () => attempt(async () => {
    if (!preview) return
    // The preview's digest makes the apply store what the preview showed, or refuse when the source changed since.
    const result = await api.importFiles(projectId, { ...preview.input, apply: true, digest: preview.result.digest })
    if (!result.version) {
      setPreview({ input: preview.input, result })
      toast.error(t('settings.files.preview.blocked'))
      return
    }
    setPreview(null)
    toast.success(t('settings.files.preview.applied', { n: result.version.number }))
    reload()
  })

  const openFile = (path: string) => attempt(async () => {
    const content = await api.getFileContent(projectId, path)
    const size = data.files.find((f) => f.path === path)?.size ?? 0
    setOpen({ path, binary: content.binary, size, text: content.text ?? '', version: content.version })
  })

  const saveOpen = () => attempt(async () => {
    if (!open) return
    if (saved(await api.saveFile(projectId, { path: open.path, baseVersion: open.version, text: open.text }), (n) => t('settings.files.list.saved', { n }))) setOpen(null)
  })

  const createText = () => attempt(async () => {
    const path = newPath.trim()
    const result = await api.saveFile(projectId, { path, baseVersion: base, text: '' })
    if (saved(result, (n) => t('settings.files.list.saved', { n })) && result.version) {
      setNewPath('')
      setOpen({ path, binary: false, size: 0, text: '', version: result.version.number })
    }
  })

  const upload = async (file: File) => attempt(async () => {
    const path = uploadPath.current
    const base64 = toBase64(new Uint8Array(await file.arrayBuffer()))
    if (saved(await api.saveFile(projectId, { path, baseVersion: base, base64 }), (n) => t('settings.files.list.saved', { n }))) {
      if (path === newPath.trim()) setNewPath('')
      if (open?.path === path) setOpen(null)
    }
  })

  const chooseUpload = (path: string) => {
    uploadPath.current = path
    uploadInput.current?.click()
  }

  const remove = (path: string, message: (n: number) => string) => attempt(async () => {
    if (saved(await api.deleteFile(projectId, path, base), message) && open?.path.startsWith(path)) setOpen(null)
  })

  const setSource = (source: FilesSource) => attempt(async () => {
    await api.setFilesSource(projectId, source)
    toast.success(t('settings.files.sourceSaved', { source: t(`settings.files.sources.${source}`) }))
    filesQ.reload()
  })

  const download = () => attempt(async () => {
    const blob = await api.exportFilesZip(projectId)
    const url = URL.createObjectURL(blob)
    const a = document.createElement('a')
    a.href = url
    a.download = `${projectId}-files-v${base}.zip`
    a.click()
    URL.revokeObjectURL(url)
  })

  const toggleHistory = (version: number) => attempt(async () => {
    setHistory(history?.version === version ? null : { version, changes: await api.getFilesChanges(projectId, version) })
  })

  const issues = [...refused, ...data.issues]
  return (
    <div className="stack">
      <div className="card">
        <div className="card-head">{t('settings.files.sourceTitle')}</div>
        <div className="card-body stack">
          <div className="segmented" role="radiogroup" aria-label={t('settings.files.sourceTitle')}>
            {SOURCES.map((s) => (
              <button key={s} role="radio" aria-checked={data.source === s} className={data.source === s ? 'active' : ''}
                onClick={() => { if (data.source !== s) void setSource(s) }}>
                {t(`settings.files.sources.${s}`)}
              </button>
            ))}
          </div>
          <p className="muted" style={{ margin: 0, fontSize: 12 }}>{t(`settings.files.sourceHints.${data.source}`)}</p>
        </div>
      </div>

      <div className="card">
        <div className="card-head">
          {data.version
            ? t('settings.files.version', { n: data.version.number, origin: t(`settings.files.origins.${data.version.origin}`), date: formatTime(data.version.createdAt) })
            : t('settings.files.list.title')}
          <span className="spacer" />
          <button className="btn" onClick={() => zipInput.current?.click()}>{t('settings.files.importZip')}</button>
          <button className="btn" disabled={!data.version} onClick={download}>{t('settings.files.download')}</button>
        </div>
        <div className="card-body stack">
          {!data.version && <p className="muted" style={{ margin: 0 }}>{t('settings.files.noVersion')}</p>}
          <input ref={zipInput} type="file" accept=".zip,application/zip" hidden aria-label={t('settings.files.importZip')}
            onChange={(e) => { const file = e.target.files?.[0]; e.target.value = ''; if (file) void importZip(file) }} />
          <input ref={uploadInput} type="file" hidden aria-label={t('settings.files.list.upload')}
            onChange={(e) => { const file = e.target.files?.[0]; e.target.value = ''; if (file) void upload(file) }} />
          <div className="row wrap">
            <label htmlFor={ids.serverPath} className="muted">{t('settings.files.serverPath')}</label>
            <input id={ids.serverPath} className="input sm grow" value={serverPath} placeholder={t('settings.files.serverPathPlaceholder')}
              onChange={(e) => setServerPath(e.target.value)} />
            <button className="btn" disabled={!serverPath.trim()} onClick={() => void previewImport({ baseVersion: base, apply: false, serverPath: serverPath.trim() })}>
              {t('settings.files.importFolder')}
            </button>
          </div>
          <p className="muted" style={{ margin: 0, fontSize: 12 }}>{t('settings.files.importHint')}</p>
          {preview && <ImportPreview preview={preview.result} issueText={issueText} onApply={applyImport} onCancel={() => setPreview(null)} />}
        </div>
      </div>

      <SkillsCard data={data} profile={profile} issueText={issueText}
        onRemove={(skill) => void remove(skill.folder, (n) => t('settings.files.skills.removed', { name: skill.name, n }))}
        onSteps={(skill, steps) => void attempt(async () => {
          const errors = await api.bindSkillSteps(projectId, { folder: skill.folder, steps, profileVersion: data.profileVersion })
          if (errors.length > 0) {
            toast.error(validationText(errors[0]!))
            return
          }
          toast.success(t('settings.files.skills.bound', { name: skill.name, n: data.profileVersion + 1 }))
          filesQ.reload()
        })} />

      <div className="card">
        <div className="card-head">{t('settings.files.list.title')}</div>
        <div className="card-body stack">
          {data.files.map((f) => (
            <div key={f.path} className="row">
              <button className="btn sm mono grow" style={{ justifyContent: 'flex-start' }} onClick={() => void openFile(f.path)}>{f.path}</button>
              {f.executable && <Chip>{t('settings.files.list.executable')}</Chip>}
              <span className="faint mono">{formatBytes(f.size)}</span>
              <button className="btn sm" onClick={() => chooseUpload(f.path)}>{t('settings.files.list.replace')}</button>
              <button className="btn sm" onClick={() => void remove(f.path, (n) => t('settings.files.list.deleted', { path: f.path, n }))}>{t('settings.files.list.delete')}</button>
            </div>
          ))}
          <div className="row wrap">
            <label htmlFor={ids.newPath} className="muted">{t('settings.files.list.add')}</label>
            <input id={ids.newPath} className="input sm grow mono" value={newPath} placeholder={t('settings.files.list.pathPlaceholder')}
              onChange={(e) => setNewPath(e.target.value)} />
            <button className="btn" disabled={!newPath.trim()} onClick={() => void createText()}>{t('settings.files.list.createText')}</button>
            <button className="btn" disabled={!newPath.trim()} onClick={() => chooseUpload(newPath.trim())}>{t('settings.files.list.upload')}</button>
          </div>
          {open && (
            <div className="stack">
              <label htmlFor={ids.editor} className="mono">{t('settings.files.list.editing', { path: open.path })}</label>
              {open.binary
                ? <p className="muted" style={{ margin: 0 }}>{t('settings.files.list.binary', { size: formatBytes(open.size) })}</p>
                : <textarea id={ids.editor} className="textarea mono" rows={16} value={open.text} onChange={(e) => setOpen({ ...open, text: e.target.value })} />}
              <div className="row">
                {!open.binary && <button className="btn primary" onClick={() => void saveOpen()}>{t('settings.files.list.save')}</button>}
                <button className="btn" onClick={() => setOpen(null)}>{t('settings.files.list.close')}</button>
              </div>
            </div>
          )}
        </div>
      </div>

      {issues.length > 0 && (
        <div className="card">
          <div className="card-head">{t('settings.files.issues.title')}</div>
          <div className="card-body stack">
            <IssueList issues={issues} issueText={issueText} />
          </div>
        </div>
      )}

      <div className="card">
        <div className="card-head">{t('settings.files.history.title')}</div>
        <div className="card-body stack">
          {(versionsQ.data ?? []).length === 0 && <p className="muted" style={{ margin: 0 }}>{t('settings.files.history.empty')}</p>}
          {(versionsQ.data ?? []).map((v) => (
            <div key={v.number} className="stack">
              <div className="row">
                <span className="grow">{t('settings.files.version', { n: v.number, origin: t(`settings.files.origins.${v.origin}`), date: formatTime(v.createdAt) })}</span>
                <span className="faint mono">{formatBytes(v.bytes)}</span>
                <button className="btn sm" onClick={() => void toggleHistory(v.number)}>
                  {history?.version === v.number ? t('settings.files.history.hide') : t('settings.files.history.show')}
                </button>
              </div>
              {history?.version === v.number && <ChangeList changes={history.changes} />}
            </div>
          ))}
        </div>
      </div>
    </div>
  )
}

/** Skills with the steps they are bound to (the profile's `skills[].steps`), their size and warnings. */
function SkillsCard({ data, profile, issueText, onRemove, onSteps }: {
  data: ProjectFiles
  profile: Profile
  issueText: (issue: FileIssue) => string
  onRemove: (skill: FilesSkill) => void
  onSteps: (skill: FilesSkill, steps: string[]) => void
}) {
  const { t } = useTranslation()
  // Skills attach to steps an agent runs: the built-in agent steps and the custom agent steps.
  const steps = [
    ...profile.steps.filter((s) => s.executor === 'claude' || s.executor === 'codex').map((s) => ({ key: s.kind as string, name: s.name })),
    ...profile.customSteps.filter((c) => c.kind === 'agent').map((c) => ({ key: c.name, name: c.name })),
  ]
  return (
    <div className="card">
      <div className="card-head">{t('settings.files.skills.title')}</div>
      <div className="card-body stack">
        {data.skills.length === 0 && <p className="muted" style={{ margin: 0 }}>{t('settings.files.skills.empty')}</p>}
        {data.skills.map((skill) => {
          const warnings = data.issues.filter((i) => i.path === skill.folder || i.path.startsWith(`${skill.folder}/`))
          return (
            <div key={skill.folder} className="stack" style={{ gap: 6 }}>
              <div className="row">
                <span className="mono grow">{skill.name}</span>
                {skill.allowedTools && <Hint text={t('settings.files.skills.codexNote')}><Chip tone="human">Codex</Chip></Hint>}
                {warnings.length > 0 && (
                  <Hint text={warnings.map(issueText).join('; ')}><Chip tone="failed">{t('settings.files.skills.issues', { count: warnings.length })}</Chip></Hint>
                )}
                <span className="faint">{t('settings.files.skills.fileCount', { count: skill.files, size: formatBytes(skill.bytes) })}</span>
                <button className="btn sm" aria-label={t('settings.files.skills.remove', { name: skill.name })} onClick={() => onRemove(skill)}>
                  {t('settings.files.list.delete')}
                </button>
              </div>
              <div className="row wrap" role="group" aria-label={`${t('settings.files.skills.steps')}: ${skill.name}`}>
                {steps.map((step) => {
                  const on = skill.steps.includes(step.key)
                  return (
                    <label key={step.key} className="row" style={{ gap: 4, fontSize: 12 }}>
                      <input type="checkbox" checked={on}
                        onChange={() => onSteps(skill, on ? skill.steps.filter((s) => s !== step.key) : [...skill.steps, step.key])} />
                      {step.name}
                    </label>
                  )
                })}
              </div>
            </div>
          )
        })}
      </div>
    </div>
  )
}

function ImportPreview({ preview, issueText, onApply, onCancel }: {
  preview: FilesImportPreview
  issueText: (issue: FileIssue) => string
  onApply: () => void
  onCancel: () => void
}) {
  const { t } = useTranslation()
  const blocked = preview.issues.some((i) => i.blocking)
  return (
    <div className="banner warn" style={{ flexDirection: 'column', alignItems: 'stretch' }}>
      <div className="banner-title">{t('settings.files.preview.title')}</div>
      <div className="muted">{t('settings.files.preview.hint')}</div>
      {preview.changes.length === 0 ? <div>{t('settings.files.preview.noChanges')}</div> : <ChangeList changes={preview.changes} />}
      {preview.issues.length > 0 && <IssueList issues={preview.issues} issueText={issueText} />}
      <div className="row">
        <button className="btn primary" disabled={blocked} onClick={onApply}>{t('settings.files.preview.apply')}</button>
        <button className="btn" onClick={onCancel}>{t('settings.files.preview.cancel')}</button>
      </div>
    </div>
  )
}

function ChangeList({ changes }: { changes: FileChange[] }) {
  const { t } = useTranslation()
  return (
    <div className="stack" style={{ gap: 6 }}>
      {changes.map((c) => (
        <div key={c.path} className="stack" style={{ gap: 4 }}>
          <div className="row">
            <span className="mono grow">{c.path}</span>
            <Chip tone={c.change === 'removed' ? 'failed' : c.change === 'added' ? 'done' : 'neutral'}>{t(`settings.files.history.changes.${c.change}`)}</Chip>
          </div>
          {c.diff ? <DiffView diff={c.diff} maxHeight={240} /> : <span className="faint">{t('settings.files.history.noDiff')}</span>}
        </div>
      ))}
    </div>
  )
}

function IssueList({ issues, issueText }: { issues: FileIssue[]; issueText: (issue: FileIssue) => string }) {
  const { t } = useTranslation()
  return (
    <div className="stack" style={{ gap: 4 }}>
      {issues.map((issue, i) => (
        <div key={`${issue.path}:${issue.code}:${issue.line ?? ''}:${i}`} className="row">
          <Chip tone={issue.blocking ? 'failed' : 'human'}>{issue.blocking ? t('settings.files.issues.error') : t('settings.files.issues.warning')}</Chip>
          <span className="mono">{issue.path}{issue.line ? `:${issue.line}` : ''}</span>
          <span>{issueText(issue)}</span>
        </div>
      ))}
    </div>
  )
}
