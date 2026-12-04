# T-014: Уведомления: письмо через Microsoft Graph

- **Статус:** done
- **Этап:** M2 — Интеграции
- **MVP:** нет
- **Зависит от:** [T-005](T-005-orchestrator-engine.md)
- **ADR:** [ADR-0017](../docs/adr/0017-notifications-and-access.md)

## Цель

Письмо, когда задача ждёт человека: вопрос, утверждение плана, STOP, ревью PR.

## Что сделать

- [x] Регистрация приложения и права на отправку
- [x] Шаблоны писем со ссылкой на экран задачи
- [x] Настройка получателей

## Критерии готовности

- При переходе задачи в «ждёт человека» приходит письмо

## Как сделано

- **Когда.** Письмо уходит на каждый эпизод ожидания: вопросы Refinement, утверждение плана, STOP. Ожидания «ревью PR» в фабрике сейчас нет (`pr_review` есть в схеме, но ни один переход его не ставит: после Publish PR задача заканчивается `pr_open`), шаблон для него готов. Задачи прогонов eval писем не получают.
- **Outbox.** Переход задачи в ожидание (событие `waiting_human` или `stopped`) в той же транзакции пишет строку в `notifications` (миграция V0024), ключ — id события: письмо не теряется и не уходит дважды за один эпизод. Новый контейнер `src/Factory.Notifications` (ссылается только на Domain и Data): `NotificationWorker` раз в `Interval` (15 с) забирает строки с арендой на 5 минут. Если эпизод закончился (человек уже ответил или задача ждёт снова), письмо пропускается (`no_longer_waiting`). Ошибка отправки — повтор через 1, 2, 4… минут, не дольше часа (или сколько просит `Retry-After`), всего `MaxAttempts` (8) попыток; 400 от Graph — сразу `failed`. Ошибки — в логе и в карточке настроек.
- **Graph.** `GraphMailSender`: токен по client credentials (`POST {Instance}/{tenant}/oauth2/v2.0/token`, scope `https://graph.microsoft.com/.default`) на обычном `HttpClient`, без MSAL и Graph SDK; токен живёт до 5 минут до истечения, на 401 берётся новый один раз. Письмо — `POST /v1.0/users/{Sender}/sendMail` в MIME (base64): multipart/alternative с текстом и HTML.
- **Шаблоны** (`NotificationMail`): тема `[проект] задача: что нужно`; в теле — вопросы списком, кратко план или причина STOP, ссылка на экран задачи `{Factory:Url}/tasks/{id}`. Всё из задачи (заголовок, вопросы, план, причина) приходит из тикета или от агента — экранируется, длинное обрезается. Языка у пользователя или проекта в фабрике нет, поэтому язык писем общий: `Factory:Notifications:Language` (`en` по умолчанию или `ru`).
- **Получатели.** Список проекта хранится в фабрике (`project_notification_recipients`), не в профиле — формат профиля не менялся. Карточка «Уведомления по почте» в настройках проекта: адреса, откуда уходит почта, последние 10 писем с итогом (отправлено, ошибка, не отправлено и почему). API: `GET/PUT /api/projects/{id}/notifications`. Если у проекта никого нет, письма получает общий список `Factory:Notifications:Recipients`. Автор ручной задачи (имя входа в серверном режиме — UPN, то есть адрес) получает письма своей задачи (`NotifyTaskAuthor`, по умолчанию включено); в локальном режиме автор — `local`, ему не пишем. Автору тикета GitHub/Jira не пишем: с ним фабрика говорит комментариями в тикете.
- **Без настроек** почта выключена, фабрика работает как раньше: воркер один раз пишет об этом в лог при старте, а письма в outbox помечаются `not_configured`.
- **Проверка готовности** (T-035): группа «Уведомления» — получен ли токен и есть ли в нём роль `Mail.Send`, и есть ли кому писать. Письмо при проверке не отправляется.
- **Тесты:** `tests/Factory.Notifications.Tests` (Graph на поддельном `HttpMessageHandler`, шаблоны, воркер и проверка на Podman), `HumanActionTests.Each_waiting_episode_queues_one_mail_with_the_transition`, `FactoryApiTests.Notification_recipients_…`, `NotificationRecipientsTests`, `domain/notifications.test.ts`.

## Настройка

Ключи конфигурации (секреты — только через переменные окружения или хранилище секретов, не в файлах репозитория):

| Ключ | Что это |
|---|---|
| `Factory:Notifications:Graph:TenantId` | Directory (tenant) ID; пусто — берётся `Factory:Auth:TenantId` |
| `Factory:Notifications:Graph:ClientId` | Application (client) ID регистрации для почты |
| `Factory:Notifications:Graph:ClientSecret` | секрет этой регистрации (переменная `Factory__Notifications__Graph__ClientSecret`) |
| `Factory:Notifications:Graph:Sender` | ящик, от которого уходят письма, например `factory@acme.example` |
| `Factory:Notifications:Recipients` | общий список адресов для проектов без своих получателей |
| `Factory:Notifications:Language` | `en` (по умолчанию) или `ru` |
| `Factory:Notifications:NotifyTaskAuthor` | писать ли автору ручной задачи (по умолчанию `true`) |
| `Factory:Url` | адрес фабрики для ссылок в письмах; пусто — адрес, который слушает фабрика (`urls`) |
| `Factory:Notifications:Enabled` | `false` выключает воркер целиком |

Если задана только часть `Graph` (например, `ClientId` без `Sender`), фабрика не стартует и называет недостающий ключ.

### Регистрация приложения в Entra ID

1. Entra ID → App registrations → New registration: имя, например `Dark Factory mail`, «Accounts in this organizational directory only», Redirect URI не нужен. Отдельная регистрация, а не та, что для входа (`Factory:Auth`): у её секрета будет право отправлять почту, лишнее для входа.
2. Certificates & secrets → New client secret; значение — в `Factory:Notifications:Graph:ClientSecret`. Записать Application (client) ID и Directory (tenant) ID.
3. Завести ящик-отправитель (shared mailbox подойдёт, лицензия ему не нужна), например `factory@acme.example`.
4. Дать право отправлять почту только от этого ящика — один из двух способов:
   - **RBAC for Applications в Exchange Online (рекомендуется).** В Entra ID разрешение Mail.Send не добавлять. В Exchange Online PowerShell:
     ```powershell
     New-ServicePrincipal -AppId <ClientId> -ObjectId <Object ID из Enterprise applications> -DisplayName "Dark Factory mail"
     New-ManagementScope -Name "Dark Factory sender" -RecipientRestrictionFilter "PrimarySmtpAddress -eq 'factory@acme.example'"
     New-ManagementRoleAssignment -App <ClientId> -Role "Application Mail.Send" -CustomResourceScope "Dark Factory sender"
     Test-ServicePrincipalAuthorization -Identity <ClientId> -Resource factory@acme.example
     ```
     Роли `Mail.Send` в токене тогда нет, поэтому проверка готовности показывает предупреждение «в токене нет роли Mail.Send» — это ожидаемо.
   - **Разрешение в Entra ID + application access policy.** API permissions → Add → Microsoft Graph → Application permissions → `Mail.Send` → Grant admin consent (нужна роль администратора). Само по себе это право писать от любого ящика организации, поэтому ограничить: создать mail-enabled security group, включить в неё ящик-отправитель и выполнить
     ```powershell
     New-ApplicationAccessPolicy -AppId <ClientId> -PolicyScopeGroupId sender-group@acme.example -AccessRight RestrictAccess -Description "Dark Factory sends only as its mailbox"
     Test-ApplicationAccessPolicy -AppId <ClientId> -Identity factory@acme.example
     ```
     Применение политики занимает до часа.
5. Задать ключи из таблицы, перезапустить фабрику, в настройках проекта добавить получателей и запустить проверку готовности: в группе «Уведомления» должен быть получен токен.
