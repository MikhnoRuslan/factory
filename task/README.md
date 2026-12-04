# Задачи Dark Factory

Список работ по реализации фабрики. Основа — [ADR](../docs/adr/README.md), PoC в [poc/](../poc/) и схемы на Miro-борде.

Статусы: ⚪ `todo` → 🟡 `in-progress` → 🟢 `done`. Статус меняется в файле задачи и в таблице ниже.

## MVP: первый сквозной путь

Ручная задача → Refinement → Planning → утверждение плана → Implement → Write tests → Critic → приёмка → PR в GitHub, с live-статусом в UI.

Задачи MVP отмечены в таблице. Bitbucket, Jira, Graph, security-гейты, настройки в UI, память проекта, авторизация и evals идут после MVP.

## M0 — Фундамент

| Задача | MVP | Зависит от | Статус |
|---|---|---|---|
| [T-001: Скелет решения фабрики](T-001-solution-skeleton.md) | ✅ | — | 🟢 done |
| [T-002: Factory DB: схема и миграции](T-002-factory-db.md) | ✅ | T-001 | 🟢 done |
| [T-003: Локальный запуск и конфигурация](T-003-local-environment.md) | ✅ | T-001, T-002 | 🟢 done |
| [T-029: Проверить условия подписок](T-029-subscription-terms.md) | ✅ | — | 🟢 done |

## M1 — Ядро: оркестрация и агенты

| Задача | MVP | Зависит от | Статус |
|---|---|---|---|
| [T-004: Маршрут задачи (Pipeline)](T-004-pipeline-routing.md) | ✅ | T-001 | 🟢 done |
| [T-005: Orchestrator: очередь шагов, lease, допуск задач](T-005-orchestrator-engine.md) | ✅ | T-002, T-004 | 🟢 done |
| [T-006: Профиль проекта `.factory/`](T-006-project-profile.md) | ✅ | T-002 | 🟢 done |
| [T-007: Agent Runner: Claude Code и Codex](T-007-agent-runner.md) | ✅ | T-002, T-003 | 🟢 done |
| [T-008: Контракты шагов: пакеты контекста, JSON-схемы, промпты](T-008-step-contracts-and-prompts.md) | ✅ | T-007 | 🟢 done |
| [T-009: Workspace: git worktree на задачу](T-009-workspace-manager.md) | ✅ | T-003 | 🟢 done |
| [T-031: Память проекта: хранение, запись, куратор](T-031-memory-storage-and-learning.md) |  | T-002, T-005, T-008 | 🟢 done |
| [T-032: Память проекта: выдача в пакете контекста и lint](T-032-memory-context-and-lint.md) |  | T-031, T-008 | 🟢 done |
| [T-033: Встроенные агенты и skills шагов](T-033-builtin-agents-and-skills.md) | ✅ | T-007, T-008 | 🟢 done |
| [T-034: Planning: два плана и синтез](T-034-planning-two-plans-and-synthesis.md) | ✅ | T-008, T-033 | 🟢 done |

## M2 — Интеграции

| Задача | MVP | Зависит от | Статус |
|---|---|---|---|
| [T-010: SCM Gateway: GitHub](T-010-scm-github.md) | ✅ | T-009 | 🟢 done |
| [T-011: SCM Gateway: Bitbucket](T-011-scm-bitbucket.md) |  | T-010 | ⚪ todo |
| [T-012: Приём задач: ручной ввод и GitHub Issues](T-012-intake-manual-and-github.md) | ✅ | T-005, T-010 | 🟢 done |
| [T-013: Приём задач: Jira](T-013-intake-jira.md) |  | T-012 | 🟢 done |
| [T-014: Уведомления: письмо через Microsoft Graph](T-014-notifications-graph.md) |  | T-005 | 🟢 done |
| [T-047: Имя ветки задачи по тикету](T-047-task-branch-naming.md) |  | T-009, T-012, T-019, T-024 | 🟢 done |

## M3 — Приёмка и выпуск

| Задача | MVP | Зависит от | Статус |
|---|---|---|---|
| [T-015: Приёмка: подготовка окружения и сервисов](T-015-acceptance-environment.md) | ✅ | T-006, T-009 | 🟢 done |
| [T-016: Приёмка: тестовые гейты и baseline](T-016-acceptance-test-gates.md) | ✅ | T-015 | 🟢 done |
| [T-017: Приёмка: security](T-017-acceptance-security-gates.md) |  | T-015, T-007 | 🟢 done |
| [T-018: Приёмка: вердикт, отчёт, цикл фиксов](T-018-acceptance-verdict-and-fix-loop.md) | ✅ | T-016, T-005 | 🟢 done |
| [T-019: Выпуск: Publish PR и merge policy](T-019-release-publish-pr.md) | ✅ | T-018, T-010 | 🟢 done |

## M4 — Factory API и UI

| Задача | MVP | Зависит от | Статус |
|---|---|---|---|
| [T-020: Решение по UI: Blazor или React](T-020-ui-technology-decision.md) | ✅ | — | 🟢 done |
| [T-021: Factory API: REST и live-события](T-021-factory-api.md) | ✅ | T-005, T-006 | 🟢 done |
| [T-022: UI: Дашборд, Проект, Задача](T-022-ui-dashboard-project-task.md) | ✅ | T-020, T-021 | 🟢 done |
| [T-023: UI: Inbox, Решение человека, Новая задача](T-023-ui-human-loop.md) | ✅ | T-022 | 🟢 done |
| [T-024: UI: Настройки проекта](T-024-ui-project-settings.md) |  | T-022, T-006 | 🟢 done |
| [T-025: Доступ: локально без авторизации, на сервере AD](T-025-auth.md) |  | T-021 | 🟢 done |
| [T-035: Проверка готовности проекта](T-035-project-readiness-check.md) |  | T-016, T-017, T-024, T-007 | 🟢 done |
| [T-036: Файлы профиля и скиллы, которые хранит фабрика](T-036-factory-stored-project-files.md) |  | T-024, T-033, T-006 | 🟢 done |
| [T-046: Выбор скиллов в редакторе своего шага](T-046-custom-step-skills.md) |  | T-024, T-036, T-033 | 🟢 done |

## M5 — Evals и эксплуатация

| Задача | MVP | Зависит от | Статус |
|---|---|---|---|
| [T-026: Eval-датасет v1](T-026-eval-dataset-v1.md) |  | — | 🟢 done |
| [T-027: Eval Harness и экран Evals](T-027-eval-harness.md) |  | T-026, T-019, T-022 | 🟢 done |
| [T-028: Учёт лимитов подписок](T-028-subscription-limits.md) |  | T-007, T-005 | 🟢 done |
| [T-037: Исправления по итогам eval-прогона 3](T-037-eval-run-3-fixes.md) |  | T-027, T-028, T-007, T-008 | 🟡 in-progress |
| [T-038: Критик и судья учатся на решениях человека](T-038-critic-judge-learn-from-humans.md) |  | T-037, T-031, T-032 | 🟡 in-progress |
| [T-039: Локальный проект — уже склонированный репозиторий](T-039-local-working-copy-project.md) |  | T-009, T-010, T-019, T-024, T-035 | 🟡 in-progress |
| [T-040: Проверка готовности и гейты на большом .NET-репозитории](T-040-readiness-on-large-dotnet-repo.md) |  | T-015, T-016, T-035 | 🟢 done |
| [T-041: Строгость по риску изменения и доказательства в PR](T-041-risk-tiers-and-pr-evidence.md) |  | T-019, T-017, T-037 | 🟡 in-progress |
| [T-042: Уязвимые зависимости .NET встроенной командой](T-042-dotnet-native-sca.md) |  | T-015, T-017, T-035 | 🟢 done |
| [T-045: Переменные окружения проекта](T-045-project-environment-variables.md) |  | T-015, T-016, T-035 | 🟢 done |

## Порядок работ для MVP

1. T-029 (проверка условий подписок, параллельно с разработкой), T-001, T-020
2. T-002, T-003, T-004, T-006
3. T-005, T-007, T-009
4. T-008, T-010, T-015
5. T-012, T-016, T-021
6. T-018, T-022
7. T-019, T-023
8. T-033, T-034 (решение 2026-12-01: встроенные агенты и skills шагов, два плана в Planning)

Репозиторий публичный: в задачах и коде не должно быть деталей клиентских проектов.
