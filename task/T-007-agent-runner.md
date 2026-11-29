# T-007: Agent Runner: Claude Code и Codex

- **Статус:** done
- **Этап:** M1 — Ядро: оркестрация и агенты
- **MVP:** да
- **Зависит от:** [T-002](T-002-factory-db.md), [T-003](T-003-local-environment.md)
- **ADR:** [ADR-0004](../docs/adr/0004-agent-integration.md), [ADR-0005](../docs/adr/0005-model-roles.md), [ADR-0010](../docs/adr/0010-agent-rules-file.md)

## Цель

Запуск шагов агентов через CLI по подписке с потоком логов, токенов и лимитов в БД.

## Что сделать

- [x] Перенести из PoC-1: `ProcessRunner`, `ClaudeCodeBackend`, `CodexBackend`, парсеры стримов, валидатор результата
- [x] Отдельный профиль Claude Code для фабрики (`CLAUDE_CONFIG_DIR` + одноразовый вход) — проверить, что личные MCP, плагины, skills и глобальный `CLAUDE.md` не протекают
- [x] Изоляция Codex (`CODEX_HOME`, `--ignore-user-config`), проверить глобальный `~/.codex/AGENTS.md`
- [x] Правила проекта: `AGENTS.md` в Claude через `--append-system-prompt-file`
- [x] Сопоставление коротких имён моделей из профиля (`opus-5.5`, `gpt-6.2-sol`) с идентификаторами CLI
- [x] Логи, токены, лимиты подписки (`rate_limit_event`) — в БД и в live-поток для UI
- [x] Таймаут, отмена, убийство дерева процессов; невалидный JSON — 1 повтор, не считается раундом
- [x] Фиксированные версии CLI и тесты парсеров на записанных стримах

## Критерии готовности

- Шаг Claude и шаг Codex проходят на тестовом репозитории
- В профиле фабрики нет личных настроек пользователя

## Заметки

Основа: `poc/AgentRunner.Poc`. Находки: `poc/README.md`.

## Что сделано

- `Factory.AgentRunner/Agents`: `IAgentBackend` с адаптерами `ClaudeCodeBackend` и `CodexBackend`, `ProcessRunner` (задача через stdin, stdin всегда закрывается, дерево процессов убивается по таймауту и отмене, возврат только после выхода), парсеры стримов с событиями по мере поступления, `ModelNames` (`opus-5.5` → `claude-opus-5-5`, остальные имена как есть, переопределение в настройках).
- Изоляция Claude: `CLAUDE_CONFIG_DIR` фабрики, `--setting-sources project --strict-mcp-config --mcp-config {} --disable-slash-commands --no-session-persistence`, `CLAUDE_CODE_DISABLE_AUTO_MEMORY=1`. Изоляция Codex: `CODEX_HOME` фабрики, `--ignore-user-config --ignore-rules --ephemeral`; глобальный `AGENTS.md` Codex лежит в `CODEX_HOME`, поэтому чужой не читается. Шаги, которые только читают код (Refinement, Planning, Critic, Judge), идут с инструментами чтения у Claude и `--sandbox read-only` у Codex.
- `AgentStepRunner`: worktree и блокировка задачи (T-009), задача из контракта шага (`IStepContracts`, реализует T-008), heartbeat каждую треть lease (потеря lease отменяет агента), строки лога пачками в `agent_logs` с `pg_notify('agent_logs')`, сырой стрим gzip-файлом в `<DataDirectory>/logs/<task>/`, токены в `token_usage`, лимиты Claude в `rate_limit_snapshots`, проверка ответа по схеме с одним повтором в той же попытке, коммит после шагов, которые меняют код, затем `CompleteAsync` или `FailAsync`.
- `AgentWorker`: слоты по числу параллельных шагов (по умолчанию 2); выключен, пока нет контрактов шагов.
- `./factory.ps1 login -Agent claude|codex` — одноразовый вход в профили фабрики.
- Тесты `tests/Factory.AgentRunner.Tests`: парсеры на записанных стримах, аргументы и окружение CLI (изоляция), имена моделей, процесс (stdin, убийство дерева, отсутствующий CLI), шаг целиком с поддельным агентом на PostgreSQL и git. Живые тесты с настоящими CLI — `FACTORY_LIVE_AGENTS=1` после входа.

## Что осталось

- Живой прогон на подписках выполнен 2026-11-29: шаг Claude и шаг Codex исправили баг в тестовом репозитории, правило из `AGENTS.md` дошло до обоих агентов. Повтор: `./factory.ps1 login -Agent claude|codex`, затем в PowerShell `$env:FACTORY_LIVE_AGENTS=1; dotnet test --project tests/Factory.AgentRunner.Tests`.
- Промпты, схемы и пакеты контекста шагов — T-008; до неё воркер агентов не запускается.
- Остановка выдачи шагов при исчерпанном лимите подписки — T-028.
- Изоляция дерева процессов агента Job Object (Windows) / cgroup (Linux): сейчас дерево убивается целиком по таймауту и отмене, а дочитывание вывода ограничено по времени.
