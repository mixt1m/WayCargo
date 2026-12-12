# Инфраструктура WayCargo

## Запуск

Для локальной разработки из корня репозитория скопируйте `.env.example` в `.env.local` и заполните обязательные пароли и ключи сервисов случайными значениями, пригодными для URL. Docker Desktop должен работать в режиме Linux-контейнеров. Порт S3 и `S3_PUBLIC_URL` меняются вместе, поскольку SigV4 включает имя хоста и порт.

```powershell
Copy-Item .env.example .env.local
$compose = @('--env-file', '.env.local', '-p', 'waycargo-local')
docker compose @compose config --quiet
foreach ($service in 'migrator', 'api', 'worker') {
    docker compose @compose build $service
    if ($LASTEXITCODE -ne 0) { throw "Image build failed for $service." }
}
docker compose @compose up -d --wait --wait-timeout 180
docker compose @compose ps --all
```

По умолчанию с хоста доступны API на `127.0.0.1:8080`, S3 на `127.0.0.1:9000` и Grafana на `127.0.0.1:3001`. В Grafana используется пользователь `admin` с паролем из файла окружения при первой инициализации тома. Prometheus собирает метрики API и Worker через внутреннюю сеть. PostgreSQL, MongoDB, Redis, RabbitMQ и Worker доступны внутри Compose.

Для закрытой демонстрации используйте отдельный `.env.demo`, имя проекта `waycargo-demo`, другие порты при одновременном запуске и отдельные секреты. Стек рассчитан на доступ с локального хоста. Для доступа участников по сети требуется внешний TLS-прокси с ограничением доступа к API, S3 и Grafana. Укажите браузерный HTTPS-адрес S3 в `S3_PUBLIC_URL`. Для Geoapify серверный ключ и квоты задаются в окружении API и Worker. Отдельный ключ тайлов с ограничением по origin передаётся браузеру через runtime-конфигурацию frontend.

```powershell
docker compose @compose stop       # Остановить контейнеры, сохранив их
docker compose @compose down       # Удалить контейнеры проекта и оставить тома
```

## Образы и диагностика

| Сервис | Образ |
| --- | --- |
| PostgreSQL/PostGIS | `postgis/postgis:17-3.5` |
| MongoDB | `mongo:8.0` |
| Redis | `redis:7-alpine` с AOF |
| RabbitMQ | `rabbitmq:4-alpine` |
| S3 | `chrislusf/seaweedfs:4.40`, режим `mini` |
| API, Worker, Migrator | Сборка `sdk:10.0.405`, запуск `aspnet:10.0.16` |
| Prometheus | `prom/prometheus:v3.5.0`, ограничение хранения 7 дней и 512 МБ |
| Grafana | `grafana/grafana:12.3.0`, источник данных Prometheus |
| Frontend | Профиль `frontend` собирает Next.js standalone из `frontend/Dockerfile` |

После настройки `.env.local` запустите `docker compose @compose --profile frontend up -d --build --wait --wait-timeout 180`. Frontend доступен на `127.0.0.1:3000` по умолчанию, готовность проверяется через `/health/live`. Публичный ключ тайлов задаётся через `GEOAPIFY_TILES_KEY`. Приложение открывайте по адресу из `WAYCARGO_PUBLIC_URL`, по умолчанию `http://localhost:3000`: другой адрес, включая `127.0.0.1`, API не примет при входе. При смене порта меняйте обе переменные. Вместе с frontend запускается Mailpit, письма подтверждения и сброса пароля открываются на `http://localhost:8025`. [Архитектура frontend](frontend/architecture.md)

CI проверяет Next.js, desktop-прототип и production-контейнер. Отдельная проверка собирает React-компоненты Tracking через Vite и проверяет восстановление соединения и отзыв доступа через Playwright.

`/health/live` проверяет ответ процесса. `/health/ready` обоих хостов проверяет PostgreSQL и миграции Platform. Для готовности Worker также нужны RabbitMQ, объявленная топология и MongoDB. При потере RabbitMQ API работает в деградированном режиме с авторитетной проверкой доступа Tracking и накоплением Outbox. При потере Redis оба хоста сохраняют готовность в деградированном режиме. Вызовы Geoapify обходятся без кеша, если доступен общий счётчик бюджета в Redis. Если бюджет проверить нельзя, вызов завершится `ProviderUnavailable`. Serilog пишет JSON в stdout, API возвращает `X-Correlation-ID`, а Prometheus получает метрики среды выполнения, HTTP и `WayCargo.Projections` через `/metrics`.

## Конфигурация API

При запуске из SDK значения передаются через переменные окружения или локальное хранилище конфигурации. Compose сопоставляет JWT, хранилища и параметры провайдера с переменными из `.env.example`.

| Секция | Настройки |
|---|---|
| `ConnectionStrings` | `Postgres` к мигрированной базе, `Redis` к общему кешу и счётчикам Geoapify |
| `Identity:Jwt` | `SigningKey` в Base64 из как минимум 32 случайных байт, при необходимости `Issuer` и `Audience` |
| `Identity:Web` | `AllowedOrigins` для отдельного origin интерфейса. Для общего origin список пуст |
| `Identity:Smtp` | Доступный API SMTP-сервер и `PublicBaseUrl` интерфейса для ссылок подтверждения и сброса пароля |
| `Mongo` | `ConnectionString`, `Database` |
| `Documents:S3` | `ServiceUrl`, `PublicServiceUrl`, `Bucket`, `AccessKey`, `SecretKey` |
| `Geoapify` | Серверный `ApiKey`, положительные `RequestsPerSecond` и `DailyCreditBudget`. Браузерные тайлы используют отдельный ключ |

Для браузерных сессий используйте HTTPS. При запуске из SDK используйте HTTPS-профиль с доверенным сертификатом. При запуске в Compose настройте дополнительный HTTPS-порт Kestrel в локальном override и примонтируйте сертификат только для чтения. Прокси, завершающий TLS перед HTTP API, требует ограниченного списка доверенных прокси и явной настройки forwarded headers для передачи исходной схемы HTTPS, в том числе для приёма JWT из браузерного SignalR. Текущий Compose публикует HTTP на loopback для диагностики.

Пример локального override для Kestrel. `WAYCARGO_TLS_PFX` указывает на доверенный браузером сертификат с именем хоста демонстрации. Порт 8080 остаётся доступен локальной диагностике, браузер обращается к 8443.

```yaml
services:
  api:
    environment:
      ASPNETCORE_HTTPS_PORTS: 8443
      ASPNETCORE_Kestrel__Certificates__Default__Path: /run/waycargo/demo.pfx
      ASPNETCORE_Kestrel__Certificates__Default__Password: "${WAYCARGO_TLS_PASSWORD:?set WAYCARGO_TLS_PASSWORD}"
    ports:
      - "127.0.0.1:8443:8443"
    volumes:
      - "${WAYCARGO_TLS_PFX:?set WAYCARGO_TLS_PFX}:/run/waycargo/demo.pfx:ro"
```

Подключите override через `-f compose.yaml -f <локальный override>`. Перед демонстрацией проверьте доступность подписанного S3 URL по отдельному HTTPS-адресу из браузера. S3-прокси должен сохранять Host и путь запроса, участвующие в подписи.

Для SMTP настройте `Identity__Smtp__Host`, `Identity__Smtp__Port`, `Identity__Smtp__EnableSsl`, `Identity__Smtp__From`, `Identity__Smtp__PublicBaseUrl` и при необходимости `Identity__Smtp__UserName` и `Identity__Smtp__Password` в окружении API. Compose направляет почту в Mailpit; для другого сервера используйте локальный override. Адрес сервера должен разрешаться из контейнера API, а `PublicBaseUrl` должен указывать на браузерный HTTPS-адрес будущего интерфейса. Для закрытой демонстрации используйте выделенный почтовый приёмник и синтетические адреса. Проверьте ссылки подтверждения и сброса пароля в полученных письмах. Для общего origin оставьте `Identity:Web:AllowedOrigins` пустым, для отдельного перечислите точные HTTPS-origins.

После миграции создайте отдельную административную учётную запись в приватном интерактивном терминале.

```powershell
docker compose @compose exec api dotnet WayCargo.Api.dll provision-administrator
```

Для запуска из SDK используйте `dotnet run --project src/Host/WayCargo.Api -- provision-administrator` с настройками той же базы. Оператор вводит пароль без эха и сразу добавляет показанный ключ TOTP в аутентификатор. Войдите с паролем и кодом TOTP. Терминал должен быть без записи сеанса и общего доступа. Пароли, ключи и сертификаты передавайте через защищённые локальные настройки и mounts.

`ApiCompositionTests` запускает production API и Worker с PostgreSQL/PostGIS, Redis, MongoDB, RabbitMQ и S3. Geoapify использует HTTP replay, почта захватывается тестовым приёмником сообщений. Тест меняет отдельные строки MongoDB и ускоряет только дедлайн тестового заказа. Для проверки отката временно включается триггер Outbox, поэтому используйте выделенную мигрированную тестовую базу и отдельный vhost.

## Миграции и операции с RabbitMQ

Migrator удерживает PostgreSQL advisory lock на выделенном соединении на протяжении всей инициализации. Он включает PostGIS и `btree_gist`, применяет миграции Platform и модулей со штатной историей в схемах владельцев, создаёт индексы MongoDB и приватный бакет Documents и объявляет топологию RabbitMQ. При сбое он завершается с ненулевым кодом, следующий запуск продолжает по истории миграций. Источники данных остаются в модулях владельцев.

```powershell
docker compose @compose run --rm migrator
docker compose @compose run --rm migrator rebuild-projections 019b0000-0000-7000-8000-000000000001
docker compose @compose run --rm migrator replay-projection-dlq
```

Для перестроения выбирайте новый идентификатор при восстановлении из копии или после очистки read model. Повторите команду с тем же идентификатором, чтобы продолжить прерванный проход. При поступлении событий consumer проекций должен работать параллельно с перестроением. После устранения причины сбоя команда replay возвращает одно сообщение из DLQ только в очередь проекций.

В Compose оба хоста запускаются после успешного Migrator. Worker повторно объявляет полный набор durable очередей, привязок, retry и DLQ через тот же `BrokerTopology` и запускает OutboxDispatcher после подтверждения RabbitMQ. При недоступности брокера объявление повторяется. Установленные подписки и топологию восстанавливает клиент RabbitMQ. На время восстановления диспетчер приостанавливает выборку новых пачек.

Worker слушает `waycargo.matching-commands-v1`, `waycargo.matching-cargo-v1`, `waycargo.matching-inputs-v1`, `waycargo.notifications-v1` и `waycargo.mongo-projections-v1`. Две доставки тяжёлых команд Matching одновременно на процесс используют lease задания. Фоновая проверка возвращает просроченный lease в очередь через PostgreSQL Outbox, сохраняя курсор. CandidateProjection, инвалидация Matching и Notifications фиксируют Inbox вместе с SQL-эффектом. MongoDB применяет версионные карточки с tombstone и дополняет историю до обработанной версии. При исчерпании попыток для проекций доступны штатные `replay-projection-dlq` и `rebuild-projections`.

Единый `BrokerTopology` задаёт обязательных получателей каждого routing key. Publisher отправляет отдельную persistent-копию в каждую обязательную очередь через default exchange с `mandatory` и publisher confirms. Исходный routing key сохраняется в свойстве `Type`. Удаление прежней topic-привязки не влияет на адресную доставку. Если хотя бы одной очереди нет или подтверждение потеряно, запись Outbox остаётся неопубликованной. Повтор использует исходный ID события и повторно отправляет копии всем получателям. Доставка остаётся at-least-once. Неизвестный routing key приводит к ошибке публикации. Retry, DLQ и replay продолжают работать с очередью конкретного потребителя.

Для Cargo обязательны Notifications, MongoDB и Matching Cargo. Для жизненного цикла Orders обязательны Notifications и MongoDB, а закрытие и отмена также идут в Tracking. События Fleet и Trips идут в Matching Inputs, завершение и отмена рейса также идут в Tracking. Подписки остальных событий описаны в контрактах v1 и коде топологии.

Matching Inputs сравнивает версию агрегата из envelope с версией машины или рейса в задании. Строго более новая версия скрывает рекомендации старого задания из HTTP-выдачи и отзывает lease у выполняющегося задания. Строки рекомендаций и подтверждённые обязательства сохраняются. Миграция переносит идентификатор машины для исторических заданий из их сохранённых рекомендаций и добавляет индексы по версии машины и рейса. Задания без исторических рекомендаций и без сохранённого ID машины проверяют входы через авторитетные порты при расчёте. Ранее помеченные опубликованными события автоматически не переотправляются.

Смена версии сохраняет Pending до перепроверки Orders при подтверждении или до обычного терминального перехода. Orders перечитывает текущие условия по авторитетным портам и переводит отклик в Invalidated, если условия существенно изменились или назначение невозможно по согласованным правилам. Фоновая обработка не запускает пересчёт рекомендаций.

Единственный API закрытой демонстрации слушает `waycargo.tracking-access-v1`. Событие завершает локальные подписки SignalR, а HTTP и каждая выдача GPS продолжают проверять актуальные права через Orders. При нескольких API RabbitMQ отдаёт событие одному экземпляру общей очереди. Для немедленного отзыва подписок на всех экземплярах потребуется доставка каждому API.

Worker запускает ограниченные пачки истечения публикаций Cargo и откликов Orders, автозакрытие по истечении 72 часов после доставки без открытого спора и очистку GPS старше 30 дней. Documents использует тот же S3-бакет и настройки в API и Worker. Очистка обрабатывает просроченные намерения загрузки, пропускает заблокированные загрузки и сверяет наличие авторитетной записи документа перед удалением. При сбое удаления намерение остаётся для повторной попытки. Параметры `Documents:OrphanAge`, `SweepInterval` и `SweepBatchSize` управляют обработкой.

API и Worker используют единый `Geoapify:BudgetScope` и один экземпляр Redis. В Compose область бюджета задаётся через `GEOAPIFY_BUDGET_SCOPE`. Для реального ключа действует [отдельная проверка Geoapify](geo/verification.md#smoke-для-api-и-worker).

`/api/v1/cargo/published/summary` читает состав, порядок и версии страницы из PostgreSQL с фильтром Published и авторитетным временем истечения. MongoDB возвращает данные совпадающих версий. При tombstone, несовпадении версии, отсутствующей карточке или сбое MongoDB API берёт всю страницу из PostgreSQL с тем же курсором по ID. `/api/v1/orders/{id}/timeline` проверяет участника и верхнюю версию через Orders, затем читает непрерывную страницу MongoDB. При пропуске версии или недоступности MongoDB читает тот же диапазон из PostgreSQL. Обе ветви отдают время с точностью до миллисекунд.

Курсоры указывают на последнюю возвращённую запись. Выбор источника не меняет порядок. Между HTTP-запросами каталог отражает текущие публикации, а новые версии хронологии могут появиться на следующих страницах. Полные страницы каталога и истории, включая административные поля, продолжают читать PostgreSQL. [Руководство по frontend](api/frontend-integration.md)

## CI и развёртывание

GitHub Actions восстанавливает пакеты в locked mode с NuGet Audit для всех зависимостей, собирает Release и три образа, проверяет Compose, мигрирует пустую базу и повторяет Migrator. Тесты используют выделенный стек с `docker/compose.test.yaml`. Для теста production API и Worker задайте `WAYCARGO_API_TEST_RABBITMQ` с отдельным vhost вместе с остальными `WAYCARGO_API_TEST_*`. Тест A03 с отключением MongoDB и RabbitMQ запускается отдельно и использует свой vhost. Отчёты проверяются на пропуски. Нагрузочный тест GPS исключён отдельным фильтром. Реальный Geoapify smoke выполняется отдельно, в CI работает HTTP replay.

Публикация образов и раскатка потребуют реестра, сервера закрытой демонстрации и секретов окружения. Workflow заканчивается сборкой и проверкой образов на runner. Срез AB01.2 включает запуск OutboxDispatcher после объявления топологии, обработчики очередей, обслуживание сроков и отзыв прав Tracking. Срез AB01.3 проверяет совместную работу API и Worker.
