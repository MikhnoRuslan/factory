# T-021: Factory API: REST и live-события

- **Статус:** done
- **Этап:** M4 — Factory API и UI
- **MVP:** да
- **Зависит от:** [T-005](T-005-orchestrator-engine.md), [T-006](T-006-project-profile.md)
- **ADR:** [ADR-0015](../docs/adr/0015-ui-technology.md)

## Цель

API для UI: проекты, задачи, шаги, логи, токены, лимиты, действия человека; live-обновления через SignalR.

## Что сделать

- [x] REST: проекты, профили, задачи, шаги, отчёты, действия человека (ответ, утверждение, взять раунд, перезапустить с подсказкой, отменить, пауза)
- [x] SignalR: статусы, лог агента, токены, лимиты
- [x] OpenAPI-описание

## Критерии готовности

- UI получает обновления без перезагрузки

## Сделано (2026-12-01)

Код в `src/Factory.Api/Api/`, контракт — `src/Factory.Web/src/api/types.ts` (формы, коды ошибок, snake_case значения, время в мс, id — строки с числовым id из БД).

| Метод | Путь | Что |
|---|---|---|
| GET | `/api/projects` | проекты с политикой merge и параллельностью из текущего профиля |
| POST | `/api/projects/inspect` | ветки, ветка по умолчанию, есть ли `.factory/factory.yaml` и `AGENTS.md` (`git ls-remote` + временный fetch одного коммита) |
| POST | `/api/projects` | подключение репозитория с профилем по умолчанию или из `.factory/`; коды формы как у мока |
| GET/PUT | `/api/projects/{id}/profile` | профиль в форме экрана настроек; сохранение через загрузчик профиля (новая версия), ошибки — 422 со списком `{path, code, params}` в путях экрана |
| POST | `/api/projects/{id}/profile/import` | импорт изменения `.factory/` из репозитория |
| GET | `/api/projects/{id}/profile/yaml` | экспорт `factory.yaml` |
| GET | `/api/tasks`, `/api/tasks/{id}` | задачи с шагами, токенами по шагам, `waiting` (вопросы, план с двумя черновиками, контекст STOP с раундами и diff), причиной очереди |
| GET | `/api/tasks/{id}/logs?after=` | строки лога агента |
| GET | `/api/tasks/{id}/acceptance` | последний отчёт приёмки (сборка, гейты, покрытие, выжившие мутанты) |
| POST | `/api/tasks` | ручная задача |
| POST | `/api/tasks/{id}/answers`, `plan/approve`, `plan/changes`, `stop`, `pause`, `resume`, `cancel` | действия человека |
| GET | `/api/limits` | показания лимитов Claude и токены Codex за сегодня |
| GET | `/api/openapi.json` | OpenAPI |
| WS | `/api/live` | SignalR, сообщение `event` с `LiveEvent`: `task_updated`, `log_line`, `limits_updated`, `profile_updated` |

- Ошибки — problem details с `code` и `params`; ожидаемые 4xx не пишутся в лог как ошибки.
- Действие человека записывается в `human_actions` и сразу применяется кодом Orchestrator (`TaskEngine.ApplyHumanActionsAsync`), поэтому ответ знает результат: 204, или 409 с кодом отказа (`invalid_state`, `round_unknown`, ...).
- Live-события: фоновый мост слушает `LISTEN task_events, agent_logs, rate_limits` (уведомления приходят после commit) и рассылает их всем клиентам; при потере соединения переподключается.
- Локальные пути к репозиториям принимаются только в локальном режиме.
- Не вошло: память проекта (T-031/T-032), evals и дневная статистика (T-027), переключение UI с мока на API (T-022).
