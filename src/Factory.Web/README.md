# Factory.Web

UI фабрики: React + TypeScript + Vite ([ADR-0015](../../docs/adr/0015-ui-technology.md)). Дизайн — [design/](../../design/README.md).

## Команды

```bash
npm install
npm run dev        # http://localhost:5173
npm test           # vitest: мок-API, доменная логика, экраны
npm run lint       # oxlint
npm run build      # проверка типов + production-сборка
```

## Устройство

| Папка | Что там |
|---|---|
| `src/api/types.ts` | Контракт Factory API: типы и интерфейс `FactoryApi`. Источник правды для бэкенда (T-021) |
| `src/api/mock/` | Мок-реализация контракта в памяти с симуляцией live-событий: токены, логи, лимиты, сценарии агентов |
| `src/api/context.ts`, `ApiContext.tsx` | Провайдер API и хуки `useApi`, `useQuery` (перезагрузка данных по live-событиям) |
| `src/domain/` | Чистая логика: полоса шагов, приоритет ожидания, форматирование, evals, шкала графиков |
| `src/components/` | Оболочка (боковая панель, шапка, поиск, лимиты), общие компоненты, diff, лог, формы человека, график |
| `src/pages/` | Экраны: Дашборд, Inbox, Все задачи, Задача, Решение человека, Новая задача, Проект, Настройки проекта, Evals, Аналитика |
| `src/styles/` | Токены и стили из HTML-прототипов дизайна |

## Подмена мока настоящим API

`src/main.tsx` создаёт `MockFactoryApi`. Когда появится Factory API, достаточно реализовать `FactoryApi` поверх REST + SignalR и передать его в `<App api={…} />`. Экраны не меняются.

## Горячие клавиши

`C` — новая задача, `T` — тема, `/` или `Ctrl K` — поиск, `G` затем `D` / `I` / `T` / `A` / `E` — Дашборд, Inbox, Задачи, Аналитика, Evals.
