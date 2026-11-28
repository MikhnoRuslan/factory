# T-015: Приёмка: подготовка окружения и сервисов

- **Статус:** todo
- **Этап:** M3 — Приёмка и выпуск
- **MVP:** да
- **Зависит от:** [T-006](T-006-project-profile.md), [T-009](T-009-workspace-manager.md)
- **ADR:** [ADR-0011](../docs/adr/0011-acceptance-gates.md), [ADR-0013](../docs/adr/0013-scm-and-workspace.md)

## Цель

Сборка проекта и сервисы для интеграционных тестов, изолированные между задачами.

## Что сделать

- [ ] restore по lock-файлам, build (упал — сразу фикс)
- [ ] Перенести `ComposeRewriter` из PoC-2: копия compose без `container_name`, случайные порты, compose-проект `factory-<task>`
- [ ] Успех `up` проверять по меткам `io.podman.compose.project`, а не по коду возврата
- [ ] Обнаружение портов и передача адресов в тесты по `services.env` из профиля
- [ ] Teardown: `podman rm -f -v` по метке проекта, затем `compose down`; удаление только адресное
- [ ] Для Testcontainers: `DOCKER_HOST` на named pipe Podman, `TESTCONTAINERS_RYUK_DISABLED=true`

## Критерии готовности

- Две задачи одного проекта параллельно поднимают свои сервисы
- После приёмки не остаётся контейнеров, сетей и томов

## Заметки

Основа: `poc/Isolation.Poc`.
