import type { Messages } from '../../types'
import type { inbox as en } from '../en/inbox'

export const inbox: Messages<typeof en> = {
  title: 'Inbox',
  tabAll: 'Все',
  tabStop: 'STOP',
  tabQuestions: 'Вопросы',
  tabPlans: 'Планы',
  tabPr: 'PR',
  empty: 'Здесь ничего не ждёт вас',
  selectItem: 'Выберите элемент слева',
  openTask: 'Открыть задачу',
  openPr: 'Открыть PR',
  sourceManual: 'ручная задача',
  sourceJira: 'из Jira',
  sourceGithub: 'из GitHub',
  task: 'Задача',
  stopJudge: 'STOP · судья',
  manualSuffix: ' · ручная',
}
