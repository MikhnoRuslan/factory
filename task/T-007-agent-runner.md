# T-007: Agent Runner: Claude Code и Codex

- **Статус:** todo
- **Этап:** M1 — Ядро: оркестрация и агенты
- **MVP:** да
- **Зависит от:** [T-002](T-002-factory-db.md), [T-003](T-003-local-environment.md)
- **ADR:** [ADR-0004](../docs/adr/0004-agent-integration.md), [ADR-0005](../docs/adr/0005-model-roles.md), [ADR-0010](../docs/adr/0010-agent-rules-file.md)

## Цель

Запуск шагов агентов через CLI по подписке с потоком логов, токенов и лимитов в БД.

## Что сделать

- [ ] Перенести из PoC-1: `ProcessRunner`, `ClaudeCodeBackend`, `CodexBackend`, парсеры стримов, валидатор результата
- [ ] Отдельный профиль Claude Code для фабрики (`CLAUDE_CONFIG_DIR` + одноразовый вход) — проверить, что личные MCP, плагины, skills и глобальный `CLAUDE.md` не протекают
- [ ] Изоляция Codex (`CODEX_HOME`, `--ignore-user-config`), проверить глобальный `~/.codex/AGENTS.md`
- [ ] Правила проекта: `AGENTS.md` в Claude через `--append-system-prompt-file`
- [ ] Сопоставление коротких имён моделей из профиля (`opus-5.5`, `gpt-6.2-sol`) с идентификаторами CLI
- [ ] Логи, токены, лимиты подписки (`rate_limit_event`) — в БД и в live-поток для UI
- [ ] Таймаут, отмена, убийство дерева процессов; невалидный JSON — 1 повтор, не считается раундом
- [ ] Фиксированные версии CLI и тесты парсеров на записанных стримах

## Критерии готовности

- Шаг Claude и шаг Codex проходят на тестовом репозитории
- В профиле фабрики нет личных настроек пользователя

## Заметки

Основа: `poc/AgentRunner.Poc`. Находки: `poc/README.md`.
