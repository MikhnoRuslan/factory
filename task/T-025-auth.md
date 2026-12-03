# T-025: Доступ: локально без авторизации, на сервере AD

- **Статус:** done
- **Этап:** M4 — Factory API и UI
- **MVP:** нет
- **Зависит от:** [T-021](T-021-factory-api.md)
- **ADR:** [ADR-0017](../docs/adr/0017-notifications-and-access.md)

## Цель

Режимы доступа по конфигурации.

## Что сделать

- [x] Локальный режим без авторизации
- [x] Серверный режим: вход через AD (Entra ID)
- [x] Аудит: кто сделал действие человека

## Критерии готовности

- В серверном режиме без входа API и UI недоступны

## Как сделано

- `Factory:Mode = Server` включает вход через Entra ID: OpenID Connect (authorization code + PKCE) на стороне Factory API и cookie-сессия, UI о входе не знает (`src/Factory.Api/Startup/Access.cs`). Настройки — `Factory:Auth` (README, раздел «Серверный режим»); без `TenantId`, `ClientId`, `ClientSecret` сервер не стартует.
- Без входа: страница UI — редирект в Entra ID, `/api/...`, negotiate хаба `/api/live` и `/api/openapi.json` — 401. Открыты только `/health` и `/health/ready` (для балансировщика). Необязательная группа `Factory:Auth:AllowedGroup`: остальным 403.
- UI (`api/http/httpApi.ts`): на 401 перезагружает страницу (не чаще раза в минуту), коды `signed_out` и `access_denied`.
- Аудит: имя входа (`preferred_username`) вместо `local` в `human_actions.actor`, `memory_events.actor_name` и `detail.actor` события `created` ручной задачи; отмена прогона eval тоже пишется от имени человека. Локальный режим пишет `local`.
- Тесты: `tests/Factory.Api.Tests/AccessTests.cs` (тестовая схема входа вместо Entra ID, без сети), `StartupTests` (проверка настроек), `httpApi.test.ts`.
