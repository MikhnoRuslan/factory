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
  codexAlternative: 'Альтернатива от Codex',
  changesComment: 'Комментарий к правкам (если план нужно переделать)',
  approvePlan: 'Утвердить план',
  planApproved: 'План утверждён, начинается реализация',
  sendChanges: 'Отправить правки',
  changesSent: 'Правки отправлены, агент переделывает план',
  reviewStop: 'Разобрать: 3 раунда рядом',
}
