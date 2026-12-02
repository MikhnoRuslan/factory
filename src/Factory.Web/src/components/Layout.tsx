import { useMemo, useRef, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { Link, NavLink, Outlet, useNavigate } from 'react-router-dom'
import { useQuery } from '../api/context'
import { formatPercent, formatTokens } from '../domain/format'
import { inboxItems, taskKey } from '../domain/task'
import { LANGUAGES, setLanguage, type Language } from '../i18n'
import { Hint } from './Tooltip'
import { useHotkeys } from '../hooks/useHotkeys'
import { TitleContext, type PageTitle } from '../hooks/usePageTitle'
import { useTheme } from '../hooks/useTheme'
import { ChartIcon, FlaskIcon, GearIcon, GridIcon, InboxIcon, ListIcon, MoonIcon, SearchIcon, SunIcon } from './icons'
import { Kbd, StatusIcon } from './ui'

export function Layout() {
  const { t } = useTranslation()
  const [title, setTitle] = useState<PageTitle>({ title: '' })
  const { theme, toggle } = useTheme()
  const navigate = useNavigate()
  const searchRef = useRef<HTMLInputElement>(null)

  useHotkeys({
    c: () => navigate('/tasks/new'),
    t: toggle,
    '/': () => searchRef.current?.focus(),
    'mod+k': () => searchRef.current?.focus(),
    'g d': () => navigate('/'),
    'g i': () => navigate('/inbox'),
    'g t': () => navigate('/tasks'),
    'g a': () => navigate('/analytics'),
    'g e': () => navigate('/evals'),
  })

  return (
    <TitleContext.Provider value={setTitle}>
      <div className="app">
        <Sidebar />
        <header className="topbar">
          <span className="page-title">
            {title.crumb && (
              <>
                {title.crumb.to ? <Link className="crumb" to={title.crumb.to}>{title.crumb.label}</Link> : <span className="crumb">{title.crumb.label}</span>}
                <span className="crumb"> / </span>
              </>
            )}
            {title.title}
          </span>
          <SearchBox inputRef={searchRef} />
          <div className="topbar-right">
            <LimitsWidget />
            <LanguageSwitcher />
            <Hint text={t('nav.toggleThemeHint')} align="end"><button className="icon-btn" onClick={toggle} aria-label={t('nav.toggleTheme')}>
              {theme === 'dark' ? <SunIcon /> : <MoonIcon />}
            </button></Hint>
          </div>
        </header>
        <Outlet />
      </div>
    </TitleContext.Provider>
  )
}

function Sidebar() {
  const { t } = useTranslation()
  const navigate = useNavigate()
  const { data: tasks } = useQuery((api) => api.listTasks())
  const { data: projects } = useQuery((api) => api.listProjects())
  const waiting = tasks ? inboxItems(tasks).length : 0
  const navClass = ({ isActive }: { isActive: boolean }) => `nav-item${isActive ? ' active' : ''}`

  return (
    <aside className="sidebar" aria-label={t('nav.navigation')}>
      <div className="brand"><span className="brand-mark"><span>DF</span></span> Dark Factory</div>
      <button className="new-task" onClick={() => navigate('/tasks/new')}>
        <span>{t('nav.newTask')}</span><Kbd>C</Kbd>
      </button>
      <NavLink className={navClass} to="/inbox">
        <InboxIcon /> {t('nav.inbox')} {waiting > 0 && <span className="badge-waiting" aria-label={t('nav.waitingBadge', { count: waiting })}>{waiting}</span>}
      </NavLink>
      <NavLink className={navClass} to="/" end><GridIcon /> {t('nav.dashboard')}</NavLink>
      <NavLink className={navClass} to="/tasks" end><ListIcon /> {t('nav.allTasks')} <span className="count">{tasks?.length ?? ''}</span></NavLink>
      <NavLink className={navClass} to="/analytics"><ChartIcon /> {t('nav.analytics')}</NavLink>
      <NavLink className={navClass} to="/evals"><FlaskIcon /> {t('nav.evals')}</NavLink>

      <div className="nav-section">
        {t('nav.projects')}
        <Hint text={t('nav.connectProject')} align="end"><Link className="nav-section-action" to="/projects/new" aria-label={t('nav.connectProject')}>+</Link></Hint>
      </div>
      {projects?.map((p) => {
        const active = tasks?.filter((t) => t.projectId === p.id && t.status === 'running').length ?? 0
        return (
          <NavLink key={p.id} className={navClass} to={`/projects/${p.id}`}>
            <span className="project-dot" style={{ background: p.color }} />{p.name}
            <span className="count">{active}/{p.maxParallel}</span>
          </NavLink>
        )
      })}

      <div className="sidebar-foot"><GearIcon /> {t('nav.localMode')}</div>
    </aside>
  )
}

function LimitsWidget() {
  const { t } = useTranslation()
  const { data } = useQuery((api) => api.getLimits())
  if (!data) return null
  const near = data.claude.status !== 'allowed'
  const color = near ? 'var(--st-waiting)' : 'var(--ex-claude)'
  return (
    <Hint text={t('limits.title')} align="end"><div className="limits">
      <span className="limit">
        <span className="chip claude"><span className="dot" />Claude</span> {t('limits.fiveHour')}
        <span className="meter" role="meter" aria-valuenow={Math.round(data.claude.fiveHour * 100)} aria-valuemin={0} aria-valuemax={100} aria-label={t('limits.fiveHourAria')}>
          <i style={{ width: formatPercent(data.claude.fiveHour), background: color }} />
        </span>
        {formatPercent(data.claude.fiveHour)}
      </span>
      <span className="limit">
        {t('limits.sevenDay')}
        <span className="meter" role="meter" aria-valuenow={Math.round(data.claude.sevenDay * 100)} aria-valuemin={0} aria-valuemax={100} aria-label={t('limits.sevenDayAria')}>
          <i style={{ width: formatPercent(data.claude.sevenDay), background: 'var(--ex-claude)' }} />
        </span>
        {formatPercent(data.claude.sevenDay)}
      </span>
      <span className="limit"><span className="chip codex"><span className="dot" />Codex</span> {t('limits.codexToday', { tokens: formatTokens(data.codex.tokensToday) })}</span>
    </div></Hint>
  )
}

function SearchBox({ inputRef }: { inputRef: React.RefObject<HTMLInputElement | null> }) {
  const { t } = useTranslation()
  const navigate = useNavigate()
  const { data: tasks } = useQuery((api) => api.listTasks())
  const [query, setQuery] = useState('')
  const [open, setOpen] = useState(false)
  const [active, setActive] = useState(0)

  const results = useMemo(() => {
    const q = query.trim().toLowerCase()
    if (!q || !tasks) return []
    return tasks.filter((t) => taskKey(t).toLowerCase().includes(q) || t.title.toLowerCase().includes(q)).slice(0, 7)
  }, [query, tasks])

  const go = (id: string) => {
    setOpen(false)
    setQuery('')
    inputRef.current?.blur()
    navigate(`/tasks/${id}`)
  }

  return (
    <div className="search" style={{ position: 'relative' }}>
      <SearchIcon />
      <input
        ref={inputRef}
        role="combobox"
        aria-expanded={open && results.length > 0}
        aria-controls="search-results"
        aria-autocomplete="list"
        aria-activedescendant={open && results[active] ? `search-option-${results[active].id}` : undefined}
        className="search-input"
        placeholder={t('nav.searchPlaceholder')}
        aria-label={t('nav.search')}
        value={query}
        onChange={(e) => { setQuery(e.target.value); setOpen(true); setActive(0) }}
        onFocus={() => setOpen(true)}
        onBlur={() => setTimeout(() => setOpen(false), 120)}
        onKeyDown={(e) => {
          if (e.key === 'ArrowDown') { setActive((a) => Math.min(a + 1, results.length - 1)); e.preventDefault() }
          if (e.key === 'ArrowUp') { setActive((a) => Math.max(a - 1, 0)); e.preventDefault() }
          if (e.key === 'Enter' && results[active]) go(results[active].id)
          if (e.key === 'Escape') { setOpen(false); inputRef.current?.blur() }
        }}
      />
      <Kbd>Ctrl K</Kbd>
      {open && results.length > 0 && (
        <div className="search-results" role="listbox" id="search-results" aria-label={t('nav.searchResults')}>
          {results.map((t, i) => (
            <div key={t.id} id={`search-option-${t.id}`} role="option" aria-selected={i === active} className={`search-result${i === active ? ' active' : ''}`} onMouseDown={() => go(t.id)}>
              <StatusIcon status={t.status} /><span className="mono faint">{taskKey(t)}</span>{t.title}
            </div>
          ))}
        </div>
      )}
    </div>
  )
}

function LanguageSwitcher() {
  const { t, i18n } = useTranslation()
  return (
    <Hint text={t('nav.language')} align="end"><select className="select sm lang-select" aria-label={t('nav.language')}
      value={i18n.resolvedLanguage} onChange={(e) => setLanguage(e.target.value as Language)}>
      {LANGUAGES.map((l) => <option key={l.code} value={l.code}>{l.label}</option>)}
    </select></Hint>
  )
}
