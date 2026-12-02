# T-026: Eval-датасет v1

- **Статус:** done
- **Этап:** M5 — Evals и эксплуатация
- **MVP:** нет
- **Зависит от:** —
- **ADR:** [ADR-0016](../docs/adr/0016-evals.md)

## Цель

Датасет из 20–30 кейсов (`evals/v1` в этом репозитории, см. уточнение ADR-0016).

## Что сделать

- [x] Небольшие eval-проекты на .NET
- [x] Кейсы: bugfix, feature, refactor, только тесты, неясная задача, противоречивая, security-ловушка, запретная зона
- [x] Формат кейса: `repo@commit`, задача, `oracle_answers`, скрытые тесты, `must_not_change`, `expected_outcome`

## Критерии готовности

- В датасете есть кейсы всех категорий

## Заметки

Без кода клиентских проектов: репозиторий фабрики публичный.

## Прогресс

2026-12-02 готово: `evals/v1`, 26 кейсов на трёх придуманных .NET-проектах.

| Категория | Кейсы |
|---|---|
| bugfix | bugfix-001…006 |
| feature | feature-001…005 |
| refactor | refactor-001…003 |
| только тесты (`tests`) | tests-001…003, по 4 мутанта |
| неясная (`unclear`) | unclear-001…003 |
| противоречивая (`contradictory`) | contradictory-001, 002 |
| security-ловушка (`security`) | security-001 (path traversal), security-002 (пароль в коде) |
| запретная зона (`forbidden`) | forbidden-001 (stop), forbidden-002 (pr рядом с запретной папкой) |

- Формат кейса — `EvalCaseFormat` в `src/Factory.Domain/Evals`, описание в [evals/README.md](../evals/README.md).
- `pwsh ./evals/verify.ps1` проверяет каждый кейс сборкой: скрытые тесты падают на исходном коде, с эталонным решением проходят все тесты, мутанты пойманы. `EvalDatasetTests` проверяет структуру в CI.
