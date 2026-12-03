import type { Messages } from '../../types'
import type { project as en } from '../en/project'

export const project: Messages<typeof en> = {
  crumb: 'Проекты',
  colQueue: 'Очередь',
  colRunning: 'Идут',
  colWaiting: 'Ждут человека',
  colDone: 'Готово',
  colStopped: 'Остановлены',
  empty: 'пусто',
  settings: 'Настройки',
  newTask: '+ Задача',
  notFound: 'Проект {{id}} не найден',
  branchOnly: 'ветка factory/<задача>, без PR',
  prOnly: 'PR only',
  autoMerge: 'auto-merge',
  slots: 'слоты {{running}}/{{max}}',
  memoryToReview_one: '{{count}} факт на проверку',
  memoryToReview_few: '{{count}} факта на проверку',
  memoryToReview_many: '{{count}} фактов на проверку',
  memoryToReview_other: '{{count}} факта на проверку',
}
