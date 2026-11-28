import type { RouteObject } from 'react-router-dom'
import { KeyedByParam } from './components/KeyedByParam'
import { Layout } from './components/Layout'
import { NotFound } from './components/NotFound'
import { AnalyticsPage } from './pages/AnalyticsPage'
import { DashboardPage } from './pages/DashboardPage'
import { DecisionPage } from './pages/DecisionPage'
import { EvalsPage } from './pages/EvalsPage'
import { InboxPage } from './pages/InboxPage'
import { MemoryPage } from './pages/MemoryPage'
import { NewProjectPage } from './pages/NewProjectPage'
import { NewTaskPage } from './pages/NewTaskPage'
import { ProjectPage } from './pages/ProjectPage'
import { ProjectSettingsPage } from './pages/ProjectSettingsPage'
import { TaskPage } from './pages/TaskPage'
import { TasksPage } from './pages/TasksPage'

export const routes: RouteObject[] = [
  {
    element: <Layout />,
    children: [
      { path: '/', element: <DashboardPage /> },
      { path: '/inbox', element: <InboxPage /> },
      { path: '/tasks', element: <TasksPage /> },
      { path: '/tasks/new', element: <NewTaskPage /> },
      { path: '/tasks/:id', element: <KeyedByParam><TaskPage /></KeyedByParam> },
      { path: '/tasks/:id/decision', element: <KeyedByParam><DecisionPage /></KeyedByParam> },
      { path: '/projects/new', element: <NewProjectPage /> },
      { path: '/projects/:id', element: <KeyedByParam><ProjectPage /></KeyedByParam> },
      { path: '/projects/:id/settings', element: <KeyedByParam><ProjectSettingsPage /></KeyedByParam> },
      { path: '/projects/:id/memory', element: <KeyedByParam><MemoryPage /></KeyedByParam> },
      { path: '/evals', element: <EvalsPage /> },
      { path: '/analytics', element: <AnalyticsPage /> },
      { path: '*', element: <NotFound /> },
    ],
  },
]
