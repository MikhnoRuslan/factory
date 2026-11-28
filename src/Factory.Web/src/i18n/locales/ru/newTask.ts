import type { Messages } from '../../types'
import type { newTask as en } from '../en/newTask'

export const newTask: Messages<typeof en> = {
  title: 'Новая задача',
  subtitle: 'Опишите задачу обычным текстом. Агент задаст уточняющие вопросы, затем покажет план на утверждение.',
  project: 'Проект',
  taskTitle: 'Название',
  titlePlaceholder: 'Например: Экспорт заказов в CSV',
  description: 'Что нужно сделать',
  descriptionPlaceholder: 'Что должно получиться, ограничения, ссылки на похожий код. Можно коротко — агент уточнит.',
  titleError: 'Название — минимум 5 символов',
  descriptionError: 'Опишите задачу подробнее — минимум 20 символов',
  hint: 'Дальше: Refinement (вопросы) → Planning (Claude + альтернатива Codex) → ваше утверждение → реализация.',
  create: 'Создать задачу',
  cancel: 'Отмена',
  created: 'Задача {{id}} создана, агент изучает её',
}
