# WayCargo · Техническая приёмка R08

15 декабря 2026 г. • `feature/waycargo-v2.2`, исходный коммит `effe68e` плюс рабочие изменения R08. [Матрица требований](requirements-matrix.md) · [Нагрузочный отчёт](scale-test.md) · [Настройка окружения](../infrastructure.md)

**Рекомендация — передать ветку на ревью для закрытой демонстрации.** Локальная функциональная регрессия прошла, шесть целевых p95 соблюдены на измеренной смеси. До объединения нужны проверка изменений и зелёный запуск GitHub Actions на итоговом коммите. Остаются пробелы по полноте измерений, общему браузерному заказу и аварийному завершению Worker. Публичный запуск не принят.

## Результаты

| Проверка | Успех | Падения | Пропуски |
|---|---:|---:|---:|
| .NET, 12 сборок, Release, параллельно до двух проектов, включая TrackingLoadTests | 450 | 0 | 0 |
| Отдельное восстановление RabbitMQ и MongoDB | 1 | 0 | 0 |
| R07, три радиуса, холодный и прогретый кеш | 1 | 0 | 0 |
| R08, полный смешанный ScaleTest | 1 | 0 | 0 |
| **Итого .NET** | **453** | **0** | **0** |
| Playwright frontend, Chromium, 2 процесса | 157 | 0 | 0 |
| Playwright Tracking с Vite | 1 | 0 | 0 |
| Дополнительный браузерный сценарий с Compose и Mailpit | 1 | 0 | 0 |

В итог вошли 15 TRX. Пилот, повторные прогоны и одиночный запуск нового регрессионного теста повторно не засчитаны. В основном прогоне Cargo 38, Documents 22, Fleet 9, Foundation 68, Identity 28, Matching 50, Orders 81, Packing 43, Platform 56, Routing 28, Tracking 9, Trips 18. Нестабильных тестов, исключённых из итогового локального результата, нет.

- Windows, PowerShell, Docker Desktop Linux, SDK 10.0.405, Node 26.14.0. В CI используется Node 24. Locked restore с транзитивным NuGet Audit и Release-сборка прошли без предупреждений. Оба npm audit показали 0 известных уязвимостей в проверенных деревьях. TypeScript, ESLint, production-сборка Next.js, Vite и сборка контейнеров API, Worker, Migrator, frontend прошли.
- Из Development API получена спецификация с 89 путями. Повторная генерация через штатный генератор с `--check` подтвердила совпадение деклараций. Проверена структура YAML [CI](../../.github/workflows/ci.yml). Публикация ветки и удалённый workflow не запускались.
- В [overview.spec.ts](../../frontend/tests/overview.spec.ts) для трёх ролей проверены 1920×1080, 1440×900, 1366×768 и 1280×800. Проверки отдельных форм и карты используют наборы размеров в соответствующих spec. Это не четыре полных повтора всех 157 тестов.
- [Смешанный прогон](scale-test.md) дал 9 600 запросов, 0 ошибок HTTP или транспорта, 10,00 / 49,91 / 99,77 RPS. Шесть из 45 заданий вернули Partial при управляемом отказе, шесть завершились после продолжения. Верхняя ступень немного ниже 100 RPS. В пилоте с очисткой кеша перед каждой серией исчерпан дневной лимит. Оба результата существенны для защиты.

## Что исправлено

1. В §13 требуется ограничивать запуск Matching. Ограничения на вызовы GIS и длительность прохода не ограничивали частоту HTTP-постановки в очередь. В [ApiHost](../../src/Host/WayCargo.Api/ApiHost.cs) добавлен отдельный фиксированный минутный интервал по JWT sub. [Маршруты](../../src/Modules/Matching/WayCargo.Matching.Adapters/MatchingEndpoints.cs) запуска и продолжения используют общий счётчик. Выбрано 30 запросов в минуту на пользователя на процесс, как у геокодирования. Значение настраивается через `Matching:JobPermitsPerMinute`. Учитываются и повторные запросы. Проверка [MatchingStartAndContinueShareAPerDriverLimitWithoutBlockingCancellation](../../tests/WayCargo.Platform.Tests/ApiCompositionTests.cs) подтверждает 429, Retry-After, доступную отмену и независимость второго пользователя. Лимиты Matrix, Routing, Packing и времени прохода прежние.
2. Требующий пустого стенда R07 при обычном запуске без флага получает Skip. Проверка TRX в CI отвергает Skip. Для R07 выделены БД, vhost, команда и обязательный отчёт. GPS-нагрузка и R08 выполняются отдельно от стандартного CI. Сбой хостинга GitHub Actions не утверждается, противоречие обнаружено по workflow и атрибуту теста.
3. Исправлен сам сценарий R08. Пилот читал пустую страницу первого прерванного задания. Итоговый тест выбирает задание с обработанными кандидатами и проверяет непустую выдачу. Сборщик статистики отфильтровывает управляющие строки терминала Docker. Общий бюджет сохранён.

## Архитектура и сценарии

Проверка опиралась на [контракты v1](../api/module-contracts.md), [границы](../adr/0001-module-boundaries.md), [Geoapify](../adr/0002-geoapify.md), [Matching](../adr/0003-matching.md), [Packing](../adr/0004-packing.md) и [подтверждение](../adr/0006-application-approval.md). Сопоставлены прежние отчёты [Geo](../geo/verification.md), [B05](../matching/verification.md), [R07](../matching/r07-verification.md), [Orders](../orders/verification.md) и [Tracking](../tracking/verification.md). Поздние дополнения определяют двусторонние отзывы, адреса для Driver, гибкий финиш и включение ИИ в приёмку.

- [ArchitectureTests](../../tests/WayCargo.Foundation.Tests/ArchitectureTests.cs) проверяет включение проектов, допустимые ссылки и циклы. Сохраняется модульный монолит. Domain содержит правила, Application координирует через порты, Adapters объединяют инфраструктуру и HTTP. Есть отступления от технологического описания §3 и неоднородность CQRS, перечисленные в матрице. Изменения границ и схем в R08 не потребовались.
- [ApplicationCommands](../../src/Modules/Orders/WayCargo.Orders.Application/ApplicationCommands.cs) выполняет пересчёт до блокировок. После входа в транзакцию повторяются проверки участника, версий Fleet, Cargo, Trips, претендентов, допуска и срока. Записи Order, назначения и плана, закрытие конкурентов, история и Outbox используют общую транзакцию. [PostgresApplicationsTests](../../tests/WayCargo.Orders.Tests/PostgresApplicationsTests.cs) проверяют проигравшего, одновременный выбор, ожидание блокировки, истечение, откат после записи и повтор ключа. Для основного груза дополнительно проверены [создание рейса и конкуренция за интервал](../../tests/WayCargo.Platform.Tests/PrimaryApplicationTests.cs).
- Отправитель и два перевозчика проходят регистрацию, подтверждение, документы, создание машины, публикацию, подбор, отклики, назначение, GPS, доставку и отзыв через [Kestrel и реальные адаптеры](../../tests/WayCargo.Platform.Tests/ApiCompositionTests.cs). Отдельно проверены чужой объект, ручная пара, второй груз в рейсе, отмена, продление с обязательной исходной точкой и [ранний финиш](../../tests/WayCargo.Platform.Tests/TripCompletionTests.cs). Спор, модерация, приостановка пользователя и аудит проверены [серверными сценариями](../../tests/WayCargo.Orders.Tests/A06PostgresTests.cs) и [UI администратора](../../frontend/tests/administration.spec.ts).
- Основные Playwright-тесты управляют HTTP-ответами. Дополнительно [Session.mjs](../../tests/R08/Session.mjs) зарегистрировал синтетический аккаунт с двумя ролями через Next.js, получил письмо Mailpit, пересоздал API, подтвердил адрес прежней ссылкой и проверил вход и оба профиля в Chromium. Полный цикл заказа с живым браузером всех трёх ролей за один проход остаётся отдельной проверкой.
- Алгоритмы проверялись на направленной Matrix, полной геометрии, временных окнах, перерывах, нескольких грузах и повреждённых размещениях. В [SearchTests](../../tests/WayCargo.Matching.Tests/SearchTests.cs) проверено 18 000 − 4 500 = 13 500 RUB и неполное значение при неизвестных расходах. Поиск ограничен эвристикой и бюджетом. Оптимальность и физическая безопасность реальной перевозки за пределами модели не установлены.

## Эксплуатация и безопасность

- Compose прошёл проверку конфигурации, пустую миграцию и повторный Migrator. Для обновления взят исторический Migrator из `git archive f407cfe`, собран отдельно в TEMP. На отдельной БД после запуска прежней и текущей версий число миграций Matching выросло с 3 до 5. На обновлённой БД прошёл сценарий R07. Сохранность заполненных прежних записей проверяли отдельно [миграция заказов и водителей](../../tests/WayCargo.Platform.Tests/PrimaryApprovalMigrationTests.cs), [рекомендации](../../tests/WayCargo.Platform.Tests/PrimaryCargoMigrationTests.cs) и [отзывы](../../tests/WayCargo.Orders.Tests/ReviewsMigrationTests.cs). При восстановлении pg_dump -Fc через pg_restore --exit-on-error в другую БД совпали 1 рейс, 6 грузов, 24 рекомендации и версия PostGIS. Резервная копия всех хранилищ совместно не проверялась.
- [A03](../../tests/WayCargo.Orders.Tests/A03ProjectionTests.cs) подтвердил повтор после записи в MongoDB до ack, паузу MongoDB, перезапуск RabbitMQ и восстановление. При остановке Redis оба хоста показали Healthy → Degraded → Healthy. [MatchingRecoveryTests](../../tests/WayCargo.Platform.Tests/MatchingRecoveryTests.cs) останавливает Worker после таймаута, поднимает новый экземпляр и проверяет продолжение с прежним ID рекомендации. Docker API и Worker штатно завершились с кодами 0. Автоматическая проверка команд отклонила дополнительный эксперимент с SIGKILL и отдельную составную команду повторного запуска контейнеров с причиной `blocked by policy`. Обрыв процесса посреди записи на уровне ОС не проверен.
- Serilog пишет JSON. У Worker доступен /metrics, Prometheus зафиксировал up=1 для обеих целей, Grafana 12.3.0 вернула database=ok. Визуализация панелей и оповещения отдельно не проверялись. Вне loopback закройте диагностические маршруты от публичного доступа.
- JWT проверяет подпись, issuer, audience, алгоритм и срок, refresh хранится как хеш на сервере. Проверены ротация семейства, блокировка, MFA, CSRF, Origin, владелец, закрытый S3, срок ссылки, отказ третьему лицу и отзыв доступа к GPS. Подробности и ограничения — в матрице. Целевые проверки доступа не доказывают отсутствие IDOR во всех сочетаниях состояний.
- Поиск в HEAD по признакам приватных ключей, JWT и присвоенных длинных ключей GIS/ИИ не дал совпадений. В истории имён файлов не найдены .env.local, .env, .pfx, .pem или .key. В Config.Env и history четырёх тестовых образов не найдены сгенерированные значения тестовых секретов, в /app нет проверенных файлов окружения и ключей. В выборке журналов API, Worker, frontend и TRX не обнаружены проверенные шаблоны токенов, параметров подписи, полей координат и синтетического адреса. Это выборочная проверка без полного сканирования всех blob и слоёв. Исходные TRX оставлены вне репозитория.
- Перед публичным развёртыванием нужны модель угроз, карантин и проверка содержимого файлов, закрытые сетевые границы, HTTPS и доверенный прокси, управление секретами и шифрование Data Protection, проверка политик S3 и хранения персональных данных, аудит журналов и всей истории, восстановление полного набора данных, нагрузка с разнообразными маршрутами, общие лимиты для нескольких реплик и мониторинг. В базовом Compose XML ключей хранится в приватном томе без шифрования.

После приёмки все сервисы проекта `waycargo-r08` остановлены, тома сохранены. Frontend завершился с кодом 143 после SIGTERM от Compose. Завершение активного браузерного запроса при остановке Next.js отдельно не проверялось. Для остальных контейнеров зафиксирован код 0.

## Стенд

В чистой PowerShell-сессии из корня клона с Docker Desktop, Node.js и SDK по global.json используйте **только свежий проект waycargo-r08**. Нужны свободные loopback-порты 55480–55488. [Environment.ps1](../../tests/R08/Environment.ps1) создаёт случайные тестовые настройки в `%TEMP%/waycargo-r08`, задаёт отдельные порты, образы, БД и vhost. Конфигурация Compose явно указывает свой env-файл. Применяется [отдельный override](../../tests/R08/compose.yaml). Штатный Worker останавливается перед исполнением тестовых хостов.

```powershell
dotnet restore WayCargo.slnx --locked-mode --force-evaluate -p:NuGetAudit=true -p:NuGetAuditMode=all
dotnet build WayCargo.slnx -c Release --no-restore -m:2
. ./tests/R08/Environment.ps1
Invoke-R08Compose --profile frontend --profile demo-data config --quiet
foreach ($service in 'migrator','api','worker','frontend') {
    Invoke-R08Compose --profile frontend build $service
}
Invoke-R08Compose --profile frontend up -d --wait --wait-timeout 180
Invoke-R08Compose run --rm --no-deps migrator
Invoke-R08Compose stop worker
Initialize-R08Tests
. ./tests/R08/Environment.ps1
```

Повторное подключение скрипта считывает ID созданных контейнеров для A03. Initialize-R08Tests вызывайте один раз. Тест меняет состояние только выделенных сервисов. Для повторного основного прогона R08 использовалась дополнительная свежая БД waycargo_final вместо общей БД waycargo для хостов Platform.

```powershell
$env:WAYCARGO_TRACKING_LOAD = '1'
$recovery = 'BrokerRedeliversAfterMongoWriteAndRecoversFromStorageAndBrokerOutages'
$filter = "FullyQualifiedName!~$recovery&FullyQualifiedName!~CompareMatchingRadiiWithColdAndWarmReplay&FullyQualifiedName!~MixedScale"
dotnet test WayCargo.slnx -c Release --no-build --no-restore -m:2 --filter $filter --logger trx --results-directory "$r08/suite"
dotnet test tests/WayCargo.Orders.Tests -c Release --no-build --filter "FullyQualifiedName~$recovery" --logger trx --results-directory "$r08/recovery"
Invoke-R08Compose exec -T postgres createdb -U waycargo waycargo_r07
Invoke-R08Compose exec -T rabbitmq rabbitmqctl add_vhost waycargo_r07
Invoke-R08Compose exec -T rabbitmq rabbitmqctl set_permissions -p waycargo_r07 waycargo '.*' '.*' '.*'
$env:POSTGRES_CONNECTION_STRING = "Host=postgres;Database=waycargo_r07;Username=waycargo;Password=$env:POSTGRES_PASSWORD"
Invoke-R08Compose run --rm --no-deps migrator
Remove-Item Env:POSTGRES_CONNECTION_STRING
$env:WAYCARGO_API_TEST_POSTGRES = $env:WAYCARGO_TEST_POSTGRES.Replace('Database=waycargo;', 'Database=waycargo_r07;')
$env:WAYCARGO_API_TEST_RABBITMQ = $env:WAYCARGO_TEST_RABBITMQ + 'waycargo_r07'
$env:WAYCARGO_R07_SCALE = '1'
dotnet test tests/WayCargo.Platform.Tests -c Release --no-build --filter 'FullyQualifiedName~CompareMatchingRadiiWithColdAndWarmReplay' --logger trx --results-directory "$r08/r07"
```

Выполните [отдельный ScaleTest](scale-test.md#план-postgresql-и-повторение) после восстановления всех сервисов. Для веб-проверок API, frontend и mail должны работать. Реальные GIS и ИИ для этих команд не нужны.

```powershell
. ./tests/R08/Environment.ps1
$env:CI = 'true'
$env:NEXT_TELEMETRY_DISABLED = '1'
Push-Location frontend
npm ci
npm audit
npx --no-install playwright install chromium
npm run typecheck
npm run lint
npm run build
npm test
Pop-Location
Push-Location tests/WayCargo.Tracking.Web.Tests
npm ci
npm audit
npx --no-install vite build
npx --no-install playwright install chromium
npm test
Pop-Location
node tests/R08/Session.mjs
npm --prefix frontend run generate:api -- http://127.0.0.1:55485/openapi/v1.json --check
Invoke-R08Compose --profile frontend stop
```

## Показ преподавателю

**ИИ.** В [инструкции GigaChat](../cargo/gigachat.md) описан показ на уже настроенном закрытом стенде. В автономном режиме начните с `cargo.spec.ts` и [теста отправляемых полей](../../tests/WayCargo.Cargo.Tests/CargoDescriptionEndpointTests.cs). Покажите исходное описание, предупреждение о передаче названия и групп, предложение, явное применение и ручную правку. Измените характеристики до применения и проверьте сброс результата. Сервер сам вычисляет итоги, GigaChat возвращает только текст до 2 000 символов. OAuth, UTF-8, ограничение очереди, отказ при ошибке TLS и отключённая интеграция проверены replay и локальными сертификатами. Подтверждение живой генерации получено от пользователя до R08. Реальные ключи и внешние вызовы в этом прогоне не использовались.

**Кодогенерация.** До остановки стенда откройте [регистрацию OpenAPI](../../src/Host/WayCargo.Api/ApiOpenApi.cs) и локальный /openapi/v1.json. Найдите CargoDescriptionRequest. Выполните последнюю команду generate:api с --check, покажите [генератор](../../frontend/scripts/generate-api.mjs), [декларации](../../frontend/src/api/generated/waycargo-v1.d.ts) и [использование компонентов](../../frontend/src/features/cargo/cargo-model.ts). Без --check генератор обновляет файл. С --check сравнивает результат в памяти и завершает процесс с ошибкой при расхождении. Этот же шаг использует CI, а npm run typecheck выявляет несовместимое использование полей.
