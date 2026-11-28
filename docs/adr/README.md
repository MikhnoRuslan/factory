# Architecture Decision Records — Dark Factory

Решения по архитектуре фабрики. Схемы: Miro-борд https://miro.com/app/board/uXjVEaNj8Y8=/ (C4 L1/L2, Factory Pipeline, «Как работает фабрика», Production, Приёмка, Формат .factory, Factory UI, Evals).

Формат каждого ADR: контекст, таблица сравнения вариантов, решение, последствия, нужен ли PoC.

Цвета в таблицах сравнения: 🟢 хорошо · 🟡 приемлемо, с оговорками · 🔴 плохо или не подходит. Выбранный вариант выделен жирным, последняя строка «Итог» — общая оценка варианта.

## Список

| № | Решение | Статус | PoC |
|---|---|---|---|
| [0001](0001-orchestration-engine.md) | Своя state machine на .NET + PostgreSQL вместо pi-durable / Temporal | Принято, подтверждено PoC-3 | PoC-3 ✅ |
| [0002](0002-factory-tech-stack.md) | Стек фабрики — .NET | Принято | |
| [0003](0003-factory-database.md) | База данных — PostgreSQL | Принято | |
| [0004](0004-agent-integration.md) | Claude Code и Codex через CLI по подписке | Принято, подтверждено PoC-1; риск по условиям подписок | PoC-1 ✅ |
| [0005](0005-model-roles.md) | Роли моделей: проверяет всегда другой провайдер | Принято | |
| [0006](0006-implement-strategy.md) | Один агент на задачу, большие задачи режутся в Planning | Принято | |
| [0007](0007-step-context-and-results.md) | Новая сессия на шаг, пакет контекста, JSON-результат | Принято | |
| [0008](0008-quality-loop.md) | Критик до 3 раундов, судья, фиксы до 3, STOP | Принято | |
| [0009](0009-project-profile.md) | Профиль `.factory/` в репо, импорт, UI, экспорт файлом | Принято | |
| [0010](0010-agent-rules-file.md) | Единый `AGENTS.md`, Claude получает его через `--append-system-prompt-file` | Пересмотрено по PoC-1 | PoC-1 ✅ |
| [0011](0011-acceptance-gates.md) | Приёмка: детерминированные гейты, baseline, пороги, метрики по изменённым строкам | Принято, уточнено PoC-4 | PoC-4 ✅ |
| [0012](0012-task-intake.md) | Приём задач и вопросы через канал источника | Принято | |
| [0013](0013-scm-and-workspace.md) | SCM Gateway (GitHub, Bitbucket), git worktree на задачу, изоляция сервисов через compose-проект | Принято, подтверждено PoC-2 | PoC-2 ✅ |
| [0014](0014-extensibility.md) | Hooks и свои шаги проекта | Принято | |
| [0015](0015-ui-technology.md) | UI: Blazor или React, SignalR | **Требует решения** | |
| [0016](0016-evals.md) | Новый eval-датасет, прогон кнопкой в UI | Принято | |
| [0017](0017-notifications-and-access.md) | Письма через Graph, AD на сервере, локально без авторизации | Принято | |

## PoC

| PoC | Что проверяем | Снимает риск | ADR |
|---|---|---|---|
| **PoC-1: Agent Runner** ✅ [результаты](../../poc/README.md) | Запуск `claude -p --output-format stream-json` и `codex exec --json` из .NET по подписке; парсинг стрима, токены, итоговый JSON; подхват `AGENTS.md` в headless; отмена и таймаут | Главный: можно ли вообще так управлять агентами | 0004, 0010 |
| **PoC-2: Изоляция** ✅ [результаты](../../poc/Isolation.Poc/README.md) | Две задачи одного проекта параллельно в worktree, у каждой свой `podman compose`; конфликты портов, контейнеров, тестовых БД | Параллельность 2 задач на проект | 0013 |
| **PoC-3: Orchestrator** ✅ [результаты](../../poc/Orchestrator.Poc/README.md) | State machine на PostgreSQL, 3 воркера, `SKIP LOCKED`, падение посреди шага, зависание дольше lease, восстановление | Надёжность своего движка вместо Temporal | 0001 |
| **PoC-4: Длительность приёмки** ✅ [результаты](../../poc/Acceptance.Poc/README.md) | Время Stryker.NET с `--since` и покрытия новых строк на реальном .NET-проекте | Реальная длительность приёмки и фиксов | 0011 |

Все четыре PoC выполнены 2026-11-28.

## До начала разработки

- Проверить условия подписок Claude и ChatGPT/Codex на автоматическое использование, в том числе на сервере ([ADR-0004](0004-agent-integration.md)).
- Принять решение по UI ([ADR-0015](0015-ui-technology.md)).
