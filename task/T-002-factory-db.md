# T-002: Factory DB: схема и миграции

- **Статус:** todo
- **Этап:** M0 — Фундамент
- **MVP:** да
- **Зависит от:** [T-001](T-001-solution-skeleton.md)
- **ADR:** [ADR-0001](../docs/adr/0001-orchestration-engine.md), [ADR-0003](../docs/adr/0003-factory-database.md)

## Цель

Схема PostgreSQL для всего состояния фабрики с версионируемыми миграциями.

## Что сделать

- [ ] Выбрать инструмент миграций (EF Core migrations или SQL-скрипты + DbUp) и зафиксировать в README
- [ ] Таблицы: projects, project_profiles (версии), tasks, step_runs, step_executions, task_events, agent_logs, token_usage, rate_limit_snapshots, acceptance_reports, human_actions
- [ ] Индексы под очередь шагов (`status, id`) и под экраны UI
- [ ] Хранение больших логов агентов: построчно в таблице с партиционированием или в файлах со ссылкой из БД — решить и описать
- [ ] Интеграционные тесты репозиториев на реальном Postgres (Testcontainers через Podman)

## Критерии готовности

- Миграции применяются на пустую БД и идемпотентны
- Тесты репозиториев зелёные

## Заметки

Схема очереди и событий проверена в PoC-3 (`poc/Orchestrator.Poc/Schema.cs`).
