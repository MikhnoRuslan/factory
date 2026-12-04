# Dark Factory

Автономная фабрика кода. Берёт задачу из UI, Jira или GitHub Issues и проводит её через весь путь: уточняет требования, планирует, пишет код и тесты, проверяет, проходит приёмку и открывает PR в GitHub или Bitbucket. Работает сразу с несколькими проектами. Агенты — Claude Code и Codex, оба через CLI по подписке. Человек нужен только на развилках: ответить на вопросы, утвердить план, принять решение, когда задача остановилась.

![Как работает Dark Factory](docs/diagrams/how-it-works.png)

<sub>Исходник схемы: [docs/diagrams/how-it-works.js](docs/diagrams/how-it-works.js) (рендер через скилл dark-diagram).</sub>

## Как это работает

1. **Вход.** Задачу ставит владелец в Factory UI, или фабрика забирает её из Jira или GitHub Issues по метке `agent` (опросом API). Вопросы по любой задаче фабрика задаёт в своём Inbox и сообщает о них письмом; в тикет она пишет только метки (`agent-question` / `agent-blocked` / `agent-failed` / `agent-done`), а готовый тикет Jira переводит в статус ревью.
2. **Ядро.** Orchestrator — собственная state machine на .NET поверх PostgreSQL. Каждый переход записывается в Factory DB. Маршрут задачи задаёт профиль проекта (`.factory/` в репозитории или настройки в UI). На проект одновременно идут не больше двух задач, у каждой свой git worktree и своё окружение `podman compose`.
3. **Подготовка.** Refinement (Claude) задаёт вопросы и пишет spec. Planning: Claude составляет план, Codex предлагает альтернативу. Для ручных задач план утверждает человек.
4. **Производство.** Implement и Write tests (Claude), затем Critic (Codex): принять или вернуть, до 3 раундов, каждый раунд — отдельный коммит. Если критик так и не согласился, Judge (Codex) выбирает лучший раунд или останавливает задачу (STOP).
5. **Приёмка.** Детерминированные гейты в изолированном окружении. Тесты: build, unit, integration, property, mutation, покрытие новых строк, линтеры — всё, кроме build, можно выключить в профиле. Security обязателен всегда: SAST, SCA, secrets, review моделью другого провайдера, политики проекта. Падения, которые уже есть на main, задачу не блокируют. Если приёмка упала, задача уходит в фикс по отчёту, до 3 раз.
6. **Выпуск.** Push ветки и PR, затем auto-merge или ревью человека — по профилю. Шаг Publish PR можно выключить: тогда результат — готовая ветка.
7. **Память проекта.** После задачи фабрика сохраняет, что узнала: команды, грабли, флаки-тесты, решения. Факт с проверенным обоснованием (документация, код, тикет, комментарий PR, лог, ответ человека) применяется сразу. Догадка без обоснования отбрасывается. Факт, который противоречит существующему, ждёт решения человека. Активные факты получает каждый шаг в пакете контекста ([ADR-0018](docs/adr/0018-project-memory.md)).
8. **Наблюдение.** UI показывает live-статус, логи, токены и лимиты подписок. Всё, что ждёт человека, собрано в Inbox и дублируется письмом. Evals прогоняют фабрику на собственном датасете со скрытыми тестами — запускаются кнопкой, перед сменой моделей и промптов.

**Принципы:**
- каждый шаг — новая сессия агента; на вход — пакет файлов, на выход — JSON по схеме ([ADR-0007](docs/adr/0007-step-context-and-results.md));
- работу Claude всегда проверяет другой провайдер ([ADR-0005](docs/adr/0005-model-roles.md));
- сдача только с доказательствами: отчёты тестов и сканов, diff.

## Состояние

| Часть | Статус |
|---|---|
| Архитектура: 18 ADR | готово, [docs/adr](docs/adr/README.md) |
| PoC 1–4: Agent Runner, изоляция, Orchestrator, длительность приёмки | готово, [poc/](poc/README.md) |
| Factory UI на React с мок-API | готово, [src/Factory.Web](src/Factory.Web/README.md) |
| Бэкенд: скелет решения, сборка, CI | готово, [Factory.slnx](Factory.slnx) |
| Бэкенд: Orchestrator, Factory API, Agent Runner, гейты | в работе, план в [task/](task/README.md) |

## Структура репозитория

| Путь | Что там |
|---|---|
| [`docs/adr/`](docs/adr/README.md) | Архитектурные решения: контекст, сравнение вариантов, решение, последствия |
| [`docs/diagrams/`](docs/diagrams/) | Схемы для документации (PNG и их исходники) |
| [`task/`](task/README.md) | План реализации: задачи T-001…T-032 по этапам, MVP отмечен |
| [`design/`](design/README.md) | Дизайн UI: бриф, спецификации экранов, дизайн-система, HTML-прототипы |
| [`poc/`](poc/README.md) | Проверочные прототипы на .NET с результатами замеров |
| [`src/Factory.Web/`](src/Factory.Web/README.md) | Factory UI: React 19, TypeScript, Vite, i18n (en/ru), vitest, Playwright |
| `src/Factory.*` | Бэкенд фабрики на .NET 10, решение [`Factory.slnx`](Factory.slnx) |
| `tests/` | Тесты бэкенда (xUnit v3 на Microsoft.Testing.Platform) |

### Проекты бэкенда

Проекты повторяют контейнеры C4 L2. Контейнеры не ссылаются друг на друга: Orchestrator раздаёт шаги воркерам через очередь в Factory DB, общие у них только `Factory.Domain`, `Factory.Data` и библиотека worktree `Factory.Workspace`. Правило проверяет `tests/Factory.Architecture.Tests`.

| Проект | Что в нём |
|---|---|
| `Factory.Domain` | Модель задачи, шага и маршрута; ни от чего не зависит |
| `Factory.Data` | Factory DB: SQL-миграции и репозитории на Npgsql ([README](src/Factory.Data/README.md)) |
| `Factory.Workspace` | Общая библиотека: git worktree и ветка на задачу, коммит раунда, откат перед повтором ([ADR-0013](docs/adr/0013-scm-and-workspace.md)) |
| `Factory.Orchestrator` | Цикл Orchestrator: допуск задач, действия человека, шаги, убившие все попытки; сама очередь шагов и переходы — в `Factory.Data/Queue` ([ADR-0001](docs/adr/0001-orchestration-engine.md)) |
| `Factory.AgentRunner` | Запуск Claude Code и Codex через CLI, разбор стрима, результат по схеме ([ADR-0004](docs/adr/0004-agent-integration.md)) |
| `Factory.Verification` | Гейты приёмки в изолированном окружении ([ADR-0011](docs/adr/0011-acceptance-gates.md)) |
| `Factory.Scm` | GitHub и Bitbucket: ветки, PR, merge policy |
| `Factory.Api` | Factory API и хост процесса: пока все воркеры работают в нём |

Общие настройки сборки — в `Directory.Build.props` (nullable, предупреждения как ошибки, анализаторы), версии пакетов — в `Directory.Packages.props`, стиль — в `.editorconfig`. PoC в `poc/` от этих настроек отключены. CI (`.github/workflows/ci.yml`) на каждый push и PR проверяет формат, собирает и тестирует бэкенд, линтит, тестирует и собирает UI.

Схемы C4, pipeline и детальные разборы этапов лежат на Miro-борде. Ссылка — в [docs/adr/README.md](docs/adr/README.md).

## Быстрый старт (UI)

```bash
cd src/Factory.Web
npm install
npm run dev     # http://localhost:5173, данные из мок-API в памяти
npm test        # юнит-тесты
npm run e2e     # сценарии в Chrome
```

Нужен Node.js 22.22.2+ или 24.15+ (минимум jsdom из lock-файла). Для PoC — .NET 10 SDK и Podman. Подробности — в README соответствующих папок.

## Быстрый старт (бэкенд)

Нужны .NET 10 SDK (версия — в `global.json`), PowerShell 7, Podman с `podman-compose` (запущенная Podman machine), Git, CLI `claude` и `codex`.

```bash
pwsh ./factory.ps1 check              # проверить окружение, ничего не меняя
pwsh ./factory.ps1 up                 # Factory DB в podman compose + Factory API на http://localhost:5180
pwsh ./factory.ps1 up -InfraOnly      # только база
pwsh ./factory.ps1 status
pwsh ./factory.ps1 down               # остановить базу; -Purge удаляет и данные

dotnet build                          # всё решение Factory.slnx
dotnet test                           # тесты из tests/; тесты БД поднимают PostgreSQL в Podman
dotnet format --verify-no-changes     # проверка стиля, как в CI
```

При старте фабрика проверяет git, движок контейнеров, `podman compose`, версии `claude` и `codex`, папку данных и Factory DB, применяет миграции. Все проблемы выводятся разом, с подсказкой, что сделать; если есть ошибки, процесс завершается с кодом 1. Отсутствие отдельных профилей агентов — пока предупреждение: агенты запускаются начиная с T-007.

### Конфигурация

Секция `Factory` (appsettings или переменные `Factory__...`), строка подключения `ConnectionStrings:FactoryDb`.

**Локально секреты и настройки машины — в `.env`** в корне репозитория: скопируйте `.env.example` в `.env` и заполните нужное (почта через Graph, Jira, токен GitHub, `Factory:Url`). Файл в `.gitignore` и в репозиторий не попадает. `./factory.ps1` читает его при каждом запуске (`up`, `check`, `login`) и пишет, какие ключи взял (без значений): строка `KEY=VALUE`, `#` — комментарий, значение можно взять в кавычки, пустое значение оставляет значение по умолчанию. Переменная, уже заданная в окружении, важнее `.env`. После правки — перезапустить `./factory.ps1 up`. Новые интеграции (например, Bitbucket) добавляют свои ключи в `.env.example`.

| Ключ | По умолчанию | Что задаёт |
|---|---|---|
| `Factory:Mode` | `Local` | `Local` — без входа, API только на loopback; `Server` — вход через Entra ID (см. «Серверный режим» ниже) |
| `Factory:Auth:TenantId`, `ClientId`, `ClientSecret` | — | Регистрация приложения в Entra ID; в режиме `Server` обязательны. Секрет — только через переменную окружения или хранилище секретов |
| `Factory:Auth:AllowedGroup` | — | Object id группы Entra ID, которой разрешён доступ; без него — всем пользователям тенанта, которым разрешено приложение |
| `Factory:Auth:Instance`, `CallbackPath`, `SignedOutCallbackPath`, `SessionLifetime` | `https://login.microsoftonline.com/`, `/signin-oidc`, `/signout-callback-oidc`, `12:00:00` | Адрес входа (другое облако), адреса возврата, срок сессии без активности |
| `Factory:DataDirectory` | `%LOCALAPPDATA%\DarkFactory` | Сырые логи агентов, worktree, профили агентов |
| `Factory:Git`, `Factory:ContainerEngine` | `git`, `podman` | `Command`, `MinVersion`, `MaxVersion`; `ContainerEngine:Command = docker` тоже работает |
| `Factory:Claude` | `claude`, 2.1.332 – <3.0.0 | плюс `ConfigDir` — отдельный профиль Claude Code (`CLAUDE_CONFIG_DIR`), по умолчанию `DataDirectory/claude` |
| `Factory:Codex` | `codex`, 0.172.0 – <1.0.0 | плюс `Home` — отдельный `CODEX_HOME`, по умолчанию `DataDirectory/codex` |
| `Factory:Startup:CheckEnvironment`, `MigrateDatabase` | `true` | Проверка окружения и миграции при старте |
| `Factory:Scm:GitHub:Token` | — (`factory.ps1` берёт `gh auth token`) | Токен GitHub для API и git по HTTPS: fine-grained, Contents и Pull requests на запись, Metadata на чтение. Без него git работает с учётными данными машины, PR не открываются |
| `Factory:Scm:GitHub:Host`, `ApiUrl` | `github.com`, `https://api.github.com/` | Для GitHub Enterprise Server: свой хост и `https://<host>/api/v3/` |
| `Factory:Scm:GitHub:MergeMethod` | `Squash` | Способ merge при `merge: auto_merge`: `Merge`, `Squash`, `Rebase`; репозиторий должен его разрешать |
| `Factory:Url` | — | Адрес UI фабрики, который открывают люди (`http://localhost:5180`): PR ссылается на свою задачу. Без него ссылки нет |
| `ConnectionStrings:FactoryDb` | база из `compose.yml` (порт 55433) | В режиме `Server` обязательна |

Верхняя граница версии CLI — защита от смены формата стрима: новую major-версию сначала проверяем, потом поднимаем `MaxVersion`.

### Серверный режим: вход через Entra ID

Локально (`./factory.ps1 up`) входа нет. На общем сервере (`Factory:Mode = Server`) фабрика сама проводит вход через Entra ID (OpenID Connect) и держит сессию в cookie; без входа недоступны ни UI, ни `/api` (включая хаб `/api/live` и `/api/openapi.json`), открыты только `/health` и `/health/ready`. Решение — в [ADR-0017](docs/adr/0017-notifications-and-access.md).

1. В Entra ID: App registrations → New registration, платформа «Web», Redirect URIs `https://<адрес фабрики>/signin-oidc` и `https://<адрес фабрики>/signout-callback-oidc` (второй — возврат после выхода).
2. Certificates & secrets → новый client secret. API permissions: достаточно `openid`, `profile`, `email` (Microsoft Graph, delegated).
3. Если доступ только для группы: Token configuration → Add groups claim (Security groups, в ID token), object id группы — в `Factory:Auth:AllowedGroup`. При членстве больше чем в 200 группах Entra ID не кладёт их в токен — тогда лучше назначить группу приложению (Enterprise applications → Users and groups, «Assignment required») и не задавать `AllowedGroup`.
4. Настройки фабрики — переменными окружения, ничего реального в репозиторий:

```bash
Factory__Mode=Server
Factory__Auth__TenantId=<directory (tenant) id>
Factory__Auth__ClientId=<application (client) id>
Factory__Auth__ClientSecret=<client secret>
Factory__Auth__AllowedGroup=<object id группы>   # необязательно
ConnectionStrings__FactoryDb=<строка подключения>
ASPNETCORE_FORWARDEDHEADERS_ENABLED=true          # за обратным прокси / балансировщиком с HTTPS
```

Фабрика должна открываться по HTTPS (cookie входа помечена `Secure`); за прокси, который снимает TLS, включите `ASPNETCORE_FORWARDEDHEADERS_ENABLED`, иначе адрес возврата будет `http://`. Выход — `POST /auth/sign-out`. Файлы UI в этом режиме кэшируются только браузером (`Cache-Control: private`), соединение хаба закрывается, когда истекает вход. Действия человека записываются с его именем входа (UPN) вместо `local`.

## Стек

.NET и PostgreSQL для ядра · Claude Code (Opus 5.5, Sonnet 5.5, Haiku 5.5) и Codex (GPT-6.2-Sol, GPT-6.2-Astra) через CLI · Podman для окружений приёмки · React + TypeScript для UI · Microsoft Graph для писем · Entra ID на сервере, без входа локально.
