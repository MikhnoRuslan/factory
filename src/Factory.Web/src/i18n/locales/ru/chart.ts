import type { Messages } from '../../types'
import type { chart as en } from '../en/chart'

export const chart: Messages<typeof en> = {
  legend: 'Легенда',
  view: 'Вид',
  chart: 'График',
  table: 'Таблица',
  date: 'Дата',
  totalUnit: 'Всего, {{unit}}',
  total: 'Всего',
  aria: '{{title}}: столбчатая диаграмма по дням',
}
