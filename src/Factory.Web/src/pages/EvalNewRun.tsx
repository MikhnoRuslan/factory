import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { useApi, useQuery } from '../api/context'
import type { EvalRun, EvalSuite } from '../api/types'
import { useToast } from '../components/toast-context'
import { chosenCases } from '../domain/evals'
import { ErrorBox, Loading } from '../components/ui'
import { Hint } from '../components/Tooltip'
import { errorText } from '../i18n'

const SUITES: (EvalSuite | 'all')[] = ['all', 'regression', 'capability']

/**
 * Chooses what a new run takes (T-044): a suite, the cases of some tags, pass^k for the dataset's few. A run of the whole
 * dataset takes hours and limits; after a change to one step's skill, its tag and the regression suite are enough.
 */
export function EvalNewRun({ onStarted, onClose }: { onStarted: (run: EvalRun) => void; onClose: () => void }) {
  const { t } = useTranslation()
  const api = useApi()
  const toast = useToast()
  const datasetQ = useQuery((a) => a.getEvalDataset())
  const [suite, setSuite] = useState<EvalSuite | 'all'>('all')
  const [tags, setTags] = useState<string[]>([])
  const [passK, setPassK] = useState(false)
  const [starting, setStarting] = useState(false)

  const dataset = datasetQ.data
  const chosen = dataset ? chosenCases(dataset, suite, tags) : []
  const repeated = chosen.filter((c) => c.passK).length
  const toggle = (tag: string) => setTags((now) => (now.includes(tag) ? now.filter((x) => x !== tag) : [...now, tag]))

  async function start() {
    setStarting(true)
    try {
      const run = await api.startEvalRun({ suite: suite === 'all' ? undefined : suite, tags: tags.length ? tags : undefined, passK: passK && repeated > 0 })
      toast.success(t('evals.started'))
      onStarted(run)
    } catch (e) {
      toast.error(errorText(e))
    } finally {
      setStarting(false)
    }
  }

  return (
    <div className="panel" style={{ padding: 16, marginBottom: 16 }} role="region" aria-label={t('evals.newRun.title')}>
      {datasetQ.error ? <ErrorBox error={datasetQ.error} /> : !dataset ? <Loading /> : (
        <div className="stack" style={{ gap: 12 }}>
          <span className="section-title">{t('evals.newRun.title')}</span>
          {dataset.cases.length > 0 && dataset.cases.every((c) => c.suite === 'regression') && (
            <span className="muted">{t('evals.newRun.saturated')}</span>
          )}
          <div className="row" style={{ gap: 12, flexWrap: 'wrap' }}>
            <span className="label">{t('evals.newRun.suite')}</span>
            <div className="segmented" role="radiogroup" aria-label={t('evals.newRun.suite')}>
              {SUITES.map((s) => {
                const count = chosenCases(dataset, s, []).length
                return (
                  <button key={s} role="radio" aria-checked={suite === s} className={suite === s ? 'active' : ''} onClick={() => setSuite(s)}>
                    {s === 'all' ? t('evals.newRun.allSuites') : t(`evals.suite.${s}`)} · {count}
                  </button>
                )
              })}
            </div>
          </div>
          <div className="row" style={{ gap: 8, flexWrap: 'wrap' }}>
            <Hint text={t('evals.newRun.tagsHint')}><span className="label">{t('evals.newRun.tags')}</span></Hint>
            {dataset.tags.map((tag) => {
              const count = chosenCases(dataset, suite, [tag]).length
              return (
                <button key={tag} className={`btn${tags.includes(tag) ? ' primary' : ''}`} aria-pressed={tags.includes(tag)}
                  disabled={count === 0 && !tags.includes(tag)} onClick={() => toggle(tag)}>
                  {tag} · {count}
                </button>
              )
            })}
          </div>
          <Hint text={t('evals.newRun.passKHint', { k: dataset.passK })}>
            <label className="row" style={{ fontSize: 12 }}>
              <input type="checkbox" checked={passK && repeated > 0} disabled={repeated === 0} onChange={(e) => setPassK(e.target.checked)} />
              {t('evals.newRun.passK', { k: dataset.passK, count: repeated })}
            </label>
          </Hint>
          <div className="row" style={{ gap: 8 }}>
            <button className="btn primary" disabled={starting || chosen.length === 0} onClick={() => void start()}>
              {t('evals.newRun.start')} · {t('evals.newRun.count', { count: chosen.length })}
            </button>
            <button className="btn ghost" onClick={onClose}>{t('evals.newRun.cancel')}</button>
          </div>
        </div>
      )}
    </div>
  )
}
