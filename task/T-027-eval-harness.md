# T-027: Eval Harness и экран Evals

- **Статус:** done
- **Этап:** M5 — Evals и эксплуатация
- **MVP:** нет
- **Зависит от:** [T-026](T-026-eval-dataset-v1.md), [T-019](T-019-release-publish-pr.md), [T-022](T-022-ui-dashboard-project-task.md)
- **ADR:** [ADR-0016](../docs/adr/0016-evals.md)

## Цель

Прогон фабрики на датасете кнопкой из UI и сравнение прогонов.

## Что сделать

- [x] Режим eval: локальный git вместо GitHub, трекер не трогается, симулятор человека по `oracle_answers`
- [x] Скрытые тесты подкладываются после выпуска
- [x] Память проекта в eval: пустая или снимок из кейса; прогон ничего в память не пишет (из T-032)
- [x] Метрики: скрытые тесты, старые тесты, гейты, `must_not_change`, исход, стоимость
- [x] Экран Evals: сводка, сравнение с прошлым прогоном, переход в задачу

## Критерии готовности

- Прогон датасета запускается из UI и сравнивается с предыдущим

## Как сделано

- `src/Factory.Verification/Evals`: `EvalHarness` (проект и задача кейса, симулятор человека, замеры), `EvalWorker` (идёт по кейсам текущего прогона), `EvalMeasurer` (копии ветки, `dotnet test`, мутанты, `must_not_change`), `HumanSimulator`, `EvalDataset`.
- `src/Factory.Scm/LocalScmProvider.cs`: `scm: local` — origin на диске, PR только запись.
- Data: миграция `V0011__evals.sql` (`eval_runs`, `eval_case_results`, `projects.eval_run_id`, канал `evals`), `EvalRepository`.
- API: `GET /api/evals`, `POST /api/evals` (`409 eval_running`, `409 eval_dataset_missing`), live-событие `eval_updated`. Датасет — `Factory:Evals:Root` (`./factory.ps1` ставит `evals/` репозитория), версия — `Factory:Evals:Version`.
- UI: экран Evals на реальном API; у кейса ссылка на задачу, колонка проверок (свои тесты, гейты, границы), ошибка — в подсказке.
- Живой замер ветки: `FACTORY_GATE_TESTS=1 dotnet test --project tests/Factory.Verification.Tests -- --filter-class "*EvalMeasurerTests"`.
