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
  prOnly: 'PR only',
  autoMerge: 'auto-merge',
  slots: 'слоты {{running}}/{{max}}',
}
