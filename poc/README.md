# PoC-1: Agent Runner

Проверка [ADR-0004](../docs/adr/0004-agent-integration.md) и [ADR-0010](../docs/adr/0010-agent-rules-file.md): можно ли из .NET управлять Claude Code и Codex в headless-режиме по подписке.

## Запуск

```bash
cd poc
dotnet test                                   # парсеры стримов и валидатор, без агентов
cd AgentRunner.Poc
dotnet run -c Release -- all                  # claude + codex + таймаут (тратит лимит подписок)
dotnet run -c Release -- claude|codex|cancel  # по отдельности
dotnet run -c Release -- claude --claude-config-dir <dir>   # отдельный профиль Claude Code
```

Каждый сценарий создаёт временный git-репозиторий с багом в `Calc.cs` и правилом в `AGENTS.md`: «поле `rules_marker` должно быть `AGENTS-OK-7731`». Если маркер в результате правильный, значит правила дошли до агента. Сырые стримы пишутся в `bin/Release/net10.0/runs/<время>/`.

## Что внутри

| Файл | Назначение |
|---|---|
| `Agents/ProcessRunner.cs` | Запуск CLI, построчное чтение stdout, задача через stdin (stdin всегда закрывается), таймаут и убийство всего дерева процессов |
| `Agents/ClaudeCodeBackend.cs` | `claude -p --output-format stream-json`, схема через `--json-schema`, правила через `--append-system-prompt-file` |
| `Agents/CodexBackend.cs` | `codex exec --json --output-schema … -o …`, задача через stdin (`-`) |
| `Agents/ClaudeStreamParser.cs`, `CodexStreamParser.cs` | Разбор событий: инструменты, сообщения, токены, лимиты, итог |
| `Agents/StepResultValidator.cs` | Проверка результата по JSON Schema на стороне фабрики |

## Результаты (2026-11-28, Claude Code 2.1.332, codex-cli 0.172.0, Windows)

| Проверка | Claude Code | Codex |
|---|---|---|
| Работает по подписке в headless | 🟢 Да (`apiKeySource: none`) | 🟢 Да |
| Задача решена, файл изменён | 🟢 Да, 8.5 с | 🟢 Да, 24.5 с |
| Результат по JSON Schema | 🟢 `structured_output` в событии `result` | 🟢 файл `-o` |
| Валидация на стороне фабрики | 🟢 Прошла | 🟢 Прошла |
| Правила из `AGENTS.md` | 🟡 Только через `--append-system-prompt-file` | 🟢 Сам читает |
| Токены | 🟢 Вход, кэш (чтение и запись), выход | 🟢 Вход, кэш, выход |
| Лимиты подписки | 🟢 `rate_limit_event`: окна 5 ч и 7 дней в % | 🔴 Не сообщает |
| Эквивалентная стоимость | 🟢 `total_cost_usd` по прайсу (с подписки не списывается) | 🔴 Нет |
| Таймаут и убийство дерева процессов | 🟢 15.1 с, утечек нет | 🟢 15.1 с, утечек нет (`cmd` → `node`) |

## Находки

1. **`AGENTS.md` в `claude -p` не подхватывается.** Не помогли ни нативное чтение, ни `CLAUDE.md` с `@AGENTS.md`: агент видит, что файл есть, но не получает содержимое. Надёжно работает только `--append-system-prompt-file AGENTS.md`. ADR-0010 изменён.
2. **В запуск фабрики протекает личная конфигурация пользователя:** MCP-серверы, плагины, skills, глобальный `~/.claude/CLAUDE.md`. Флаги `--setting-sources project --strict-mcp-config --mcp-config '{"mcpServers":{}}'` отсекают MCP и часть настроек, но глобальный `CLAUDE.md`, плагины и skills остаются. Фабрике нужен **отдельный профиль Claude Code** (`CLAUDE_CONFIG_DIR`) с одноразовым входом по подписке. С пустой папкой профиля без входа запуск падает с `api_error`, это ожидаемо.
3. **`--json-schema` у Claude не принимает `"$schema": ".../draft/2020-12/schema"`.** Схемы шагов пишем без поля `$schema`. Codex и JsonSchema.Net такие схемы принимают.
4. **Codex ждёт stdin.** Без закрытия stdin процесс может висеть. Задачу передаём через stdin (`-`), это заодно убирает проблемы с экранированием кавычек в `codex.cmd`.
5. **Codex на Windows — это `.cmd`-обёртка над node.** `Process.Kill(entireProcessTree: true)` корректно убивает всю цепочку.
6. **Codex не отдаёт лимиты подписки в JSON-стриме.** Для UI лимиты Codex придётся получать иначе или показывать только расход токенов.
7. **Кэш промптов.** Значительная часть входа идёт из кэша (у Claude 75k чтения из кэша против 25k записи на тривиальной задаче). Для учёта лимитов показываем все четыре счётчика.

## Что осталось за рамками PoC-1

- Отдельный профиль Claude Code для фабрики: создать папку, выполнить вход, повторить прогон с `--claude-config-dir`.
- Аналогичная изоляция Codex (`CODEX_HOME`, `--ignore-user-config`), проверка глобального `~/.codex/AGENTS.md`.
- Условия подписок на автоматическое использование, особенно на сервере. Технически всё работает, юридически не проверено.
