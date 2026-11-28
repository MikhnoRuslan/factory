# T-001: Скелет решения фабрики

- **Статус:** todo
- **Этап:** M0 — Фундамент
- **MVP:** да
- **Зависит от:** —
- **ADR:** [ADR-0002](../docs/adr/0002-factory-tech-stack.md)

## Цель

Создать решение фабрики на .NET 10 со структурой проектов по C4 L2, общими настройками сборки и CI.

## Что сделать

- [ ] Решение `src/` + `tests/`: Factory.Domain, Factory.Orchestrator, Factory.AgentRunner, Factory.Verification, Factory.Scm, Factory.Api, Factory.Web (заглушка до решения T-020)
- [ ] `Directory.Build.props` (nullable, warnings as errors, analyzers), `Directory.Packages.props` (центральные версии пакетов)
- [ ] `.editorconfig` и форматирование
- [ ] GitHub Actions: build + test на каждый push и PR
- [ ] README с командами локального запуска

## Критерии готовности

- `dotnet build` и `dotnet test` зелёные локально и в CI
- Структура проектов соответствует контейнерам C4 L2

## Заметки

Код PoC остаётся в `poc/` как справочный; в решение переносится по мере задач.
