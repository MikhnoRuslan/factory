import type { Messages } from '../../types'
import type { human as en } from '../en/human'

export const human: Messages<typeof en> = {
  answersSent: 'Ответы отправлены, агент продолжает',
  answerPlaceholder: 'Ваш ответ',
  sendAnswers: 'Отправить ответы',
  answerAll: 'Ответьте на все вопросы',
  steps: 'Шаги',
  files: 'Файлы:',
  risks: 'Риски',
  plansLabel: 'Планы',
  mergedPlan: 'Итоговый план',
  draft: { first: 'План 1', second: 'План 2' },
  rationale: 'Как собран итоговый план',
  source: { first: 'из плана 1', second: 'из плана 2', both: 'в обоих планах', new: 'добавлено при синтезе' },
  draftFailed: 'Этот план не получился: {{error}}',
  changesComment: 'Комментарий к правкам (если план нужно переделать)',
  approvePlan: 'Утвердить план',
  planApproved: 'План утверждён, начинается реализация',
  sendChanges: 'Отправить правки',
  changesSent: 'Правки отправлены, агент переделывает план',
  reviewStop_one: 'Разобрать: {{count}} раунд',
  reviewStop_few: 'Разобрать: {{count}} раунда рядом',
  reviewStop_many: 'Разобрать: {{count}} раундов рядом',
  reviewStop_other: 'Разобрать: {{count}} раунда рядом',
  reviewStopNoRounds: 'Разобрать остановку',
}
