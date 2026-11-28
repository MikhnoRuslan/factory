# ADR-0002: Стек фабрики — .NET

- **Статус:** Принято
- **Дата:** 2026-11-28
- **Связанные:** [ADR-0001](0001-orchestration-engine.md), [ADR-0004](0004-agent-integration.md), [ADR-0015](0015-ui-technology.md)

## Контекст

Нужно выбрать основной стек для API, Orchestrator, воркеров (Agent Runner, Verification Runner) и SCM-шлюза. Агенты (Claude Code, Codex) вызываются как внешние CLI, поэтому язык фабрики не обязан совпадать с языком SDK агентов.

## Рассмотренные варианты

🟢 хорошо · 🟡 приемлемо, с оговорками · 🔴 плохо или не подходит

| Критерий | **.NET (C#)** | TypeScript (Node) | Python |
|---|---|---|---|
| Опыт команды | 🟢 Основной стек | 🟡 Есть | 🟡 Есть |
| Запуск CLI и разбор JSON-стрима | 🟢 Process, System.Text.Json, каналы | 🟢 Хорошо | 🟢 Хорошо |
| Claude Agent SDK нативно | 🔴 Нет, только через CLI | 🟢 Да | 🟢 Да |
| Codex SDK нативно | 🟡 Через CLI | 🟢 Да | 🟡 Частично |
| Live UI | 🟢 SignalR из коробки | 🟢 WebSocket / Socket.IO | 🟡 WebSocket |
| Типизация доменной модели и state machine | 🟢 Сильная | 🟡 Средняя | 🔴 Слабая |
| Фоновые воркеры | 🟢 BackgroundService, Hosted services | 🟡 Свои воркеры | 🟡 Celery / свои |
| Деплой локально и в AWS | 🟢 Docker, один runtime | 🟢 Docker | 🟢 Docker |
| Интеграции (Graph, AD, Jira, GitHub, Bitbucket) | 🟢 Зрелые SDK | 🟢 Зрелые SDK | 🟢 Зрелые SDK |
| **Итог** | 🟢 **Выбран** | 🟡 Только для sidecar с Agent SDK | 🔴 Нет преимуществ для нас |

## Решение

.NET для всей фабрики. Агенты вызываются через CLI в headless-режиме ([ADR-0004](0004-agent-integration.md)).

Если понадобится уровень контроля, который даёт только Claude Agent SDK (тонкие hooks, permissions внутри сессии), Agent Runner можно вынести в отдельный sidecar на TypeScript. Остальная система от этого не меняется, потому что общение с Agent Runner идёт через очередь и JSON-контракт.

## Последствия

- Один стек для бэкенда, общий доменный код.
- Зависимость от формата JSON-стрима CLI: при обновлении CLI формат может меняться, нужен слой адаптеров и тесты на фикстурах стрима.
