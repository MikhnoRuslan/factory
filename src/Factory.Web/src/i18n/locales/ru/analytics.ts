import type { Messages } from '../../types'
import type { analytics as en } from '../en/analytics'

export const analytics: Messages<typeof en> = {
  title: 'Аналитика',
  period: 'Период',
  days: '{{n}} дн',
  tasksFinished: 'Задач завершено',
  overDays: 'за {{days}} дн',
  reachPr: 'Доходят до PR',
  stopped_one: '{{count}} остановлена',
  stopped_few: '{{count}} остановлены',
  stopped_many: '{{count}} остановлены',
  stopped_other: '{{count}} остановлены',
  tokens: 'Токены',
  perDay: 'в среднем {{avg}} в день',
  tokensPerTask: 'Токенов на задачу',
  finishedTasks: 'по завершённым',
  tokensPerDay: 'Токены по дням',
  tokensUnit: 'токенов',
  byOutcome: 'Задачи по итогам',
  tasksUnit: 'задач',
  merged: 'Смёржено',
  prAwaiting: 'PR ждёт ревью',
  branchReadySeries: 'Ветка без PR',
  stoppedSeries: 'Остановлено',
}
