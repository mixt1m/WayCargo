# Инфраструктура A00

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

Для закрытой демонстрации используйте отдельный `.env.demo`, имя проекта `waycargo-demo`, другие порты при одновременном запуске и отдельные секреты. Стек рассчитан на доступ с локального хоста. Для доступа участников по сети требуется внешний TLS-прокси с ограничением доступа к API, S3 и Grafana. Укажите браузерный HTTPS-адрес S3 в `S3_PUBLIC_URL`. Для Geoapify серверный ключ и квоты задаются в окружении API и Worker. Отдельный ключ тайлов с ограничением по origin нужно передавать браузеру через runtime-конфигурацию в AB01.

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
| Frontend | Профиль `frontend` принимает `WAYCARGO_FRONTEND_IMAGE` после появления приложения |

В каталоге `frontend/` пока есть только `.gitkeep`. Для AB01 нужен образ веб-приложения с HTTP на порту 3000 и собственным healthcheck. CI собирает имеющиеся React-компоненты Tracking через Vite и проверяет восстановление соединения и отзыв доступа через Playwright.

`/health/live` показывает, отвечает ли хост. `/health/ready` проверяет доступность PostgreSQL и историю миграций Platform. Compose также требует успешного Migrator перед первым запуском обоих хостов. После подключения остальных адаптеров в AB01 расширьте readiness с учётом обязательных зависимостей каждого хоста и правил деградации. Serilog пишет JSON в stdout, API возвращает `X-Correlation-ID`, а Prometheus получает метрики через `/metrics`. Экспортёр слушает метрики среды выполнения, длительность HTTP и существующий `WayCargo.Projections`. Серии проекций появляются при подключении и обработке событий.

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

Для браузерных сессий используйте HTTPS. Прямой запуск из SDK использует HTTPS-профиль. Доступ HTTP из Compose предназначен для локальной диагностики или подключения за TLS-прокси.

`ApiCompositionTests` запускает настоящий API и использует мигрированные PostgreSQL/PostGIS, Redis, MongoDB и S3. Для выделенного стека настройте `WAYCARGO_API_TEST_POSTGRES`, `WAYCARGO_API_TEST_REDIS`, `WAYCARGO_API_TEST_MONGO`, `WAYCARGO_API_TEST_S3`, `WAYCARGO_API_TEST_S3_ACCESS_KEY`, `WAYCARGO_API_TEST_S3_SECRET_KEY` и при необходимости `WAYCARGO_API_TEST_S3_BUCKET`. Тест передаёт сообщения из Outbox прямо штатным обработчикам и подставляет синтетические HTTP-ответы Geoapify. Для проверки отката тест временно включает триггер на Outbox, поэтому используйте отдельную тестовую базу.

## Миграции и операции с RabbitMQ

Migrator удерживает PostgreSQL advisory lock на выделенном соединении на протяжении всей инициализации. Он включает PostGIS и `btree_gist`, применяет миграции Platform и модулей со штатной историей в схемах владельцев, создаёт индексы MongoDB и приватный бакет Documents и объявляет топологию RabbitMQ. При сбое он завершается с ненулевым кодом, следующий запуск продолжает по истории миграций. Источники данных остаются в модулях владельцев.

```powershell
docker compose @compose run --rm migrator
docker compose @compose run --rm migrator rebuild-projections 019b0000-0000-7000-8000-000000000001
docker compose @compose run --rm migrator replay-projection-dlq
```

Для перестроения выбирайте новый идентификатор при восстановлении из копии или после очистки read model. Повторите команду с тем же идентификатором, чтобы продолжить прерванный проход. При поступлении событий consumer проекций должен работать параллельно с перестроением. После устранения причины сбоя команда replay возвращает одно сообщение из DLQ только в очередь проекций.

Перед добавлением `AddOutboxDispatcher` в AB01 обеспечьте успешный барьер объявления всех привязок на целевом брокере. В Compose барьером служит успешный Migrator. При прямом запуске хостов выполните ту же инициализацию до старта публикующего процесса. Migrator и потребители используют одну реализацию `RabbitMqConsumer.DeclareAsync` для топологии. Для Matching предусмотрены `waycargo.matching-commands-v1` и `waycargo.matching-cargo-v1`, для отзыва подписок единственного API закрытой демонстрации предусмотрена `waycargo.tracking-access-v1`. AB01 подключает соответствующие обработчики, потребителей Notifications и Projections и проверяет покрытие всех публикуемых routing keys. Доставка отзыва прав в каждую копию API потребуется при горизонтальном масштабировании.

## CI и развёртывание

GitHub Actions восстанавливает пакеты в locked mode с NuGet Audit для всех зависимостей, собирает Release и три образа, проверяет Compose, мигрирует пустую базу и повторяет Migrator. Тесты используют выделенный стек с `docker/compose.test.yaml`. Тест A03 с отключением MongoDB и RabbitMQ запускается отдельно от остальных тестов, используя собственный vhost. Отчёты проверяются на пропуски. Нагрузочный тест GPS исключён отдельным фильтром. Реальный Geoapify smoke выполняется отдельно, в CI работает HTTP replay.

Публикация образов и раскатка потребуют реестра, сервера закрытой демонстрации и секретов окружения. Workflow заканчивается сборкой и проверкой образов на runner. Срез AB01.2 включает запуск OutboxDispatcher после объявления топологии, обработчики очередей, обслуживание сроков и отзыв прав Tracking. Срез AB01.3 проверяет совместную работу API и Worker.
