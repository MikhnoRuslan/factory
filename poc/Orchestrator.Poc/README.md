# PoC-3: Orchestrator на PostgreSQL

Проверка [ADR-0001](../../docs/adr/0001-orchestration-engine.md): своя детерминированная state machine на .NET + PostgreSQL вместо pi-durable или Temporal.

## Запуск

```bash
podman run -d --name factory-poc-pg -e POSTGRES_PASSWORD=poc -e POSTGRES_DB=factory -p 55432:5432 docker.io/library/postgres:17
cd poc
dotnet test                                  # маршрут (чистая функция), без БД
cd Orchestrator.Poc
dotnet run -c Release -- e2e                 # сквозной сценарий с падениями воркеров
```

Строка подключения по умолчанию `Host=localhost;Port=55432;…`, переопределяется переменной `FACTORY_POC_DB`.

## Устройство

| Файл | Назначение |
|---|---|
| `Pipeline.cs` | Маршрут задачи — чистая функция `Decide(шаг, вердикт, состояние, опции)`: раунды критика, судья, отдельный счётчик фиксов, ожидание человека, выключаемые шаги. `Simulate` прогоняет маршрут в памяти — это эталон для проверки |
| `Schema.cs` | Таблицы `tasks`, `step_runs` (очередь шагов с lease), `step_executions` (каждое физическое выполнение), `task_events` (журнал переходов) |
| `Engine.cs` | Захват шага через `FOR UPDATE SKIP LOCKED`, heartbeat, завершение шага и переход задачи **в одной транзакции**, допуск задач с лимитом на проект (`pg_advisory_xact_lock`), возврат задачи после ответа человека |
| `Worker.cs` | Воркер с фейковым агентом: вердикт из сценария задачи, случайная длительность. Режимы отказа: `--die-on-claim N` (процесс падает посреди шага), `--stall-on-claim N` (зависает дольше lease без heartbeat) |
| `E2E.cs` | 7 задач в 2 проектах, 3 процесса-воркера, симулятор человека, проверка инвариантов |

Ключевые правила:
- Завершить шаг может только текущий владелец lease: `UPDATE … WHERE id = @id AND lease_owner = @me AND status = 'running'`. Если lease истёк и шаг забрал другой воркер, запоздалый результат отбрасывается.
- Результат шага и переход задачи пишутся в одной транзакции. Падение в любой момент оставляет либо старое, либо новое состояние.
- Задача, ждущая человека, не занимает слот проекта и не держит процесс. После ответа она снова встаёт в очередь допуска.

## Результат (2026-11-28, PostgreSQL 17 в Podman, lease 4 с, heartbeat 1 с)

```
OK  #1 happy path from Jira                    done
OK  #2 manual task, critic rejects twice       done     (утверждение плана человеком)
OK  #3 critic rejects 3 times, judge decides   done
OK  #4 acceptance fails twice, fixed           done     (2 фикса)
OK  #5 critic rejects 3 times, judge undecided stopped  judge could not decide
OK  #6 manual task with questions              done     (ответы и утверждение плана)
OK  #7 acceptance never passes                 stopped  acceptance failed, 3 fixes used

finished in               46.1s
step runs committed twice 0
reclaimed after crash     3 step runs (2 executions died mid-step)
results discarded (lease) 1
unfinished step runs      0
max active per project    alpha=2, beta=2 (limit 2)
RESULT: PASS
```

| Проверка | Результат |
|---|---|
| Путь каждой задачи в БД совпадает с эталоном `Pipeline.Simulate` | 🟢 7 из 7 |
| Воркер упал посреди шага → шаг подхвачен другим | 🟢 через ~4.4 с (время lease) |
| Воркер убит снаружи → шаг подхвачен | 🟢 |
| Воркер завис дольше lease → его запоздалый результат отброшен | 🟢 `late commit rejected, lease was lost` |
| Ни один шаг не засчитан дважды | 🟢 0 |
| Не больше 2 активных задач на проект | 🟢 максимум 2 и 2 |
| Ожидание человека без висящего процесса | 🟢 3 действия человека, задачи продолжились |
| Журнал переходов для UI и аудита | 🟢 281 событие |

## Выводы

1. Собственный движок на PostgreSQL выдерживает падения и зависания воркеров без потери и без двойного выполнения шагов. Temporal для v1 не нужен.
2. Время восстановления после падения равно lease. Для реальных шагов агентов (минуты) lease 30–60 с с heartbeat 5–10 с — разумный баланс.
3. **Повторное выполнение шага после падения — норма.** Значит, шаги агентов должны быть идемпотентными: перед повтором Agent Runner возвращает worktree к коммиту начала шага (`git reset --hard` + `git clean`). В PoC это не проверялось, фейковый агент побочных эффектов не имеет.
4. Маршрут — чистая функция, которая покрыта модульными тестами без БД. Это и есть «детерминированность» фабрики на практике.

## Не проверено

- Нагрузка: десятки проектов и сотни задач, производительность очереди.
- Идемпотентность реальных шагов агента (откат worktree перед повтором).
- `LISTEN/NOTIFY` вместо опроса очереди раз в 200 мс.
