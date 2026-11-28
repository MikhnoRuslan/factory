# T-001: Скелет решения фабрики

- **Статус:** done
- **Этап:** M0 — Фундамент
- **MVP:** да
- **Зависит от:** —
- **ADR:** [ADR-0002](../docs/adr/0002-factory-tech-stack.md)

## Цель

Создать решение фабрики на .NET 10 со структурой проектов по C4 L2, общими настройками сборки и CI.

## Что сделать

- [x] Решение `src/` + `tests/`: Factory.Domain, Factory.Orchestrator, Factory.AgentRunner, Factory.Verification, Factory.Scm, Factory.Api, Factory.Web (заглушка до решения T-020)
- [x] `Directory.Build.props` (nullable, warnings as errors, analyzers), `Directory.Packages.props` (центральные версии пакетов)
- [x] `.editorconfig` и форматирование
- [x] GitHub Actions: build + test на каждый push и PR
- [x] README с командами локального запуска

## Критерии готовности

- `dotnet build` и `dotnet test` зелёные локально и в CI
- Структура проектов соответствует контейнерам C4 L2

## Заметки

Код PoC остаётся в `poc/` как справочный; в решение переносится по мере задач.

**Итог (2026-11-28):**

- Решение — `Factory.slnx` в корне. `Factory.Web` не получил .NET-заглушку: T-020 уже решена в пользу React, UI живёт в `src/Factory.Web` и проверяется в CI отдельным job (lint, vitest, build).
- Контейнеры ссылаются только на `Factory.Domain` и общаются через очередь в БД; `Factory.Api` пока единственный хост и подключает всё. Если воркеры понадобится вынести в отдельные процессы (как в PoC-3), появятся отдельные хосты, библиотеки не меняются.
- `tests/Factory.Architecture.Tests` читает `src/*/*.csproj` и проверяет допустимые ссылки между проектами и то, что все проекты есть в решении. `tests/Factory.Api.Tests` проверяет `/health`.
- Тесты на xUnit v3, раннер — Microsoft.Testing.Platform (`global.json`): родной раннер xUnit v3 4.x, без пакетов VSTest. PoC остались на VSTest, у `poc/` свои `global.json`, `.editorconfig`, `Directory.Build.props` и `Directory.Packages.props`, чтобы корневые настройки на них не действовали. Тесты PoC запускаются из папки `poc/`: раннер выбирается по `global.json` рабочей папки.
- Анализаторы: `AnalysisLevel latest-recommended`, стиль кода проверяется при сборке, в CI — `dotnet format --verify-no-changes`.
