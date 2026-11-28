# T-010: SCM Gateway: GitHub

- **Статус:** todo
- **Этап:** M2 — Интеграции
- **MVP:** да
- **Зависит от:** [T-009](T-009-workspace-manager.md)
- **ADR:** [ADR-0013](../docs/adr/0013-scm-and-workspace.md)

## Цель

Единый интерфейс `IScmProvider` и адаптер GitHub: clone, push, PR, auto-merge.

## Что сделать

- [ ] Интерфейс `IScmProvider`
- [ ] Адаптер GitHub: clone/fetch, push ветки, создание PR, ревьюеры, auto-merge после зелёной приёмки
- [ ] Секреты (токены) хранятся в фабрике, не в профиле
- [ ] Тесты адаптера на тестовом репозитории

## Критерии готовности

- Фабрика открывает PR в тестовом репозитории GitHub
- Auto-merge срабатывает только при `merge: auto_merge`
