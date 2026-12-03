import { common } from './common'
import { dashboard } from './dashboard'
import { inbox } from './inbox'
import { tasks } from './tasks'
import { task } from './task'
import { decision } from './decision'
import { newTask } from './newTask'
import { project } from './project'
import { settings } from './settings'
import { newProject } from './newProject'
import { evals } from './evals'
import { analytics } from './analytics'
import { human } from './human'
import { chart } from './chart'
import { memory } from './memory'
import { readiness } from './readiness'

/** All strings of the language: shared vocabulary at the top level, one key per screen area. */
export const ru = { ...common, dashboard, inbox, tasks, task, decision, newTask, project, settings, newProject, evals, analytics, human, chart, memory, readiness }
