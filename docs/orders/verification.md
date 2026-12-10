# A04: отклики и атомарный выбор перевозчика

Проверено 10.12.2026 в ветке `feat/A-04-orders`, исходный HEAD `de4cbcf`.
Объём этого среза: зависимости Identity, TransportApplication и создание Confirmed Order.
Исходные Orders.Domain и 24 доменных теста сохранены. Добавлен запрет перехода с временем раньше создания отклика.

## Зависимости

- `Microsoft.AspNetCore.Identity.EntityFrameworkCore`: 10.0.15 → 10.0.16. Транзитивные Identity.Core/Stores и связанные пакеты в тестовом графе также разрешены в 10.0.16.
- `Microsoft.Bcl.Cryptography`: 10.0.2 → 10.0.16; прямая ссылка в Identity.Adapters закрепляет исправленную версию. Исходная цепочка: JwtBearer 10.0.15 → IdentityModel 8.19.2 → Microsoft.IdentityModel.Tokens → Cryptography 10.0.2.
- Причины: недостаточные ограничения обработки passkey в Identity ([GHSA-47j5-f64q-w7xc](https://github.com/advisories/GHSA-47j5-f64q-w7xc)); чрезмерное потребление CPU при проверке специально подготовленного JSON/CBOR ([GHSA-jhxf-6qff-p2jg](https://github.com/advisories/GHSA-jhxf-6qff-p2jg)). Обе исправленные версии для ветки .NET 10 — 10.0.16.
- NuGet Audit, проверка всех транзитивных зависимостей и warnings-as-errors сохранены. Подавлений предупреждений нет.
- Обновлены центральные версии и lock-файлы Identity. Force-evaluate также убрал устаревшие ссылки на BuildingBlocks.Infrastructure из двух lock-файлов Trips; проекты Trips не менялись.
- На машине установлен shared runtime 10.0.9. Проверка NuGet не подтверждает безопасность этого runtime. Для запуска с исправлениями shared framework нужен .NET/ASP.NET Core runtime 10.0.16 или новее в поддерживаемой ветке. Явная ссылка на Identity.Core в framework-проекте отклоняется SDK как избыточная (NU1510), поэтому она не используется и предупреждение не подавляется.

## Реализация

`Orders.Application` координирует команды через публичные контракты. `Orders.Adapters` содержит PostgreSQL, миграцию, HTTP, DI и отдельную регистрацию фонового истечения.

- Подача проверяет текущего перевозчика, обоих участников, машину, рейс, Published Cargo, версии, срок рекомендации и допуск Documents. Сохраняет неизменяемые снимки рекомендации и допуска. Груз и рейс при этом не меняются.
- Partial unique индексы обеспечивают один Pending на рейс и на пару водитель/груз. Перед подачей завершаются просроченные конфликты, включая другой груз того же рейса. Несколько водителей могут откликнуться на один груз.
- Срок отклика задаётся `Orders:ApplicationLifetime`, по умолчанию два часа. После подачи рекомендация может истечь или исчезнуть из кеша.
- Поддержаны чтение своих/входящих откликов, курсорная пагинация, отзыв, отказ с причиной, истечение, версия-зависимая инвалидация через `IApplicationInvalidationPort`.
- Подтверждение пересчитывает рекомендацию вне транзакции. Проверяются TermsHash и PlanHash. В READ COMMITTED через общий PostgresUnitOfWork соблюдается порядок: ключ идемпотентности → Identity по UUID → Fleet → Cargo → Trips → отклики по UUID → документы. Новая строка Order не требует блокировки ранее существующего заказа.
- После ожидания блокировок используется `clock_timestamp()`. Повторно проверяются состояния, владельцы, версии и допуск. Orders, Cargo, Trips, история, Outbox и результат команды фиксируются одной транзакцией. Проигравшие рейсы не блокируются и не изменяются.
- Expired/Invalidated фиксируются с предметным ответом без создания заказа. ProviderUnavailable/NotFoundWithinBudget сохраняют Pending. Изменение версии после расчёта возвращает конфликт без применения плана.
- Схема `orders` содержит отклики, заказы, истории, ограничения версий/состояний, индексы выборок и уникальность назначения груза/исходного отклика. SQL параметризован; чужие таблицы модуль не читает.
- API возвращает безопасную карточку без внутренней геометрии, точных адресов и документов допуска. Используются общие JSON-конвертеры, Problem Details, ETag/If-Match, Idempotency-Key, ограничение тела запроса и страницы.

HTTP:

```text
POST /api/v1/transport-applications
GET  /api/v1/transport-applications/mine
GET  /api/v1/cargo/{id}/transport-applications
GET  /api/v1/transport-applications/{id}
POST /api/v1/transport-applications/{id}/withdraw
POST /api/v1/transport-applications/{id}/reject
POST /api/v1/transport-applications/{id}/approve
```

## Проверки и воспроизведение

Среда: Windows x64, SDK 10.0.301, Docker Desktop Linux engine; PostgreSQL 17.5, PostGIS 3.5.2, образ `postgis/postgis:17-3.5`. Используется отдельный локальный контейнер `waycargo-a04-postgres`, порт 55434 только на 127.0.0.1. TestKit создаёт и удаляет отдельные БД для тестовых классов.

```powershell
docker run --name waycargo-a04-postgres -e POSTGRES_PASSWORD=a04-local-test -p 127.0.0.1:55434:5432 -d postgis/postgis:17-3.5
$env:WAYCARGO_TEST_POSTGRES='Host=127.0.0.1;Port=55434;Database=postgres;Username=postgres;Password=a04-local-test'
dotnet restore WayCargo.slnx --locked-mode
dotnet list WayCargo.slnx package --vulnerable --include-transitive --no-restore
dotnet build WayCargo.slnx -c Release --no-restore
dotnet test tests/WayCargo.Orders.Tests -c Release --no-build --no-restore
dotnet test WayCargo.slnx -c Release --no-restore
git diff --check
```

Пароль выше — только для одноразового синтетического тестового контейнера. Если контейнер уже существует, используйте `docker start waycargo-a04-postgres`.

Результат:

| Проверка | Результат |
|---|---|
| Locked restore | Успех |
| NuGet Audit всего решения, включая transitive | Уязвимые пакеты не обнаружены |
| Release build решения | 0 warnings, 0 errors |
| Orders | 47 passed, 0 failed, 0 skipped: 25 Domain + 22 PostgreSQL/HTTP |
| Identity после обновления пакетов | 28 passed, 0 skipped |
| Общий регрессионный прогон | 278 passed, 0 failed, 20 skipped |
| git diff --check | Успех |

Пропущенные проверки общего прогона: Routing (PostGIS/Redis — отдельные переменные), Fleet/Trips/Matching/Tracking (свои подключения и нагрузочная настройка), RabbitMQ и S3. Они не считаются успешно пройденными. В этом срезе запускались необходимые сервисы Orders/Identity; остальные сервисы не поднимались.

PostgreSQL-сценарии Orders покрывают конкурентную подачу и выбор, обе уникальности Pending, срок после реального ожидания блокировки Cargo, изменения цены/машины/плана/допуска/аккаунта, срок рекомендации и удаление кеша, терминальные и временные ошибки расчёта, откат после записи Cargo или Trips, откат истории/Outbox/ключа, повтор успешной и терминальной команды, отзыв/отклонение/истечение/инвалидацию, чужой доступ, HTTP-предпосылки, изменённый payload того же ключа и OpenAPI.

`ExpirationDuringRealCargoLockWaitCommitsExpiredWithoutOrder` удерживает строку другим соединением и проверяет `pg_stat_activity.wait_event_type = 'Lock'` перед ожиданием срока. Исходный Domain-тест этого не заменяет.

## Границы интеграции и следующие задачи

Тестовые SqlPorts находятся только в tests. Они реализуют контракты Identity/Cargo/Fleet/Trips/Documents на отдельных строках реального PostgreSQL, присоединённых к общей транзакции, и детерминированный двойник Matching. Это проверки настоящих блокировок/отката координатора Orders, но не полный E2E реальных модулей. Production-заглушки не добавлены, алгоритмы B не дублируются.

Для AB01 требуется композиция реальных портов в API/Worker, в частности адаптеры `ITripsPostgresScope`/`ITripsCommandScope` и аналогичные зависимости Fleet/Matching поверх одного PostgresUnitOfWork. Затем повторить конкурентные сценарии с реальными модулями и Routing replay. Текущий Program.cs не содержит этой композиции; этот срез не делает общий API Host готовым к сквозной демонстрации.

Точки подключения: `AddOrdersModule(configuration)`, `MapTransportApplications()`, `DescribeOrders("Bearer")`; Worker — `AddOrdersExpiryWorker()`. Общий Migrator должен применить `OrdersDbContext` с отдельной историей миграций. Настройки: `Orders:ApplicationLifetime`, `Orders:BatchSize` (100), `Orders:SweepInterval` (30 секунд). Хост настраивает WireJson и реальную аутентификацию.

Следующий раздел фиксирует проверку жизненного цикла в срезе A04.3.

## A04.3 — жизненный цикл заказа, 11.12.2026

- Реализованы погрузка, отправление, доставка с проверкой доказательства, ручное закрытие и отмена до погрузки. Время операций берётся из PostgreSQL после блокировок. Trips проверяет принадлежность и очередь остановок. При отмене оставшийся план рассчитывается до транзакции. Заказ, Trips, Cargo, история, Outbox и результат команды используют одну транзакцию.
- `MapOrders()` публикует список, карточку по Location подтверждения, историю с курсором и команды переходов. Для команд требуются ETag через If-Match и Idempotency-Key. Карточка ограничена данными заказа, включая цену, стороны и ссылку на доказательство.
- `IOrderReadService` отдаёт снимок доверенным межмодульным сценариям. `ITrackingAccessPolicy` проверяет принадлежность заказа отправителю, роли и состояние обоих аккаунтов, статус заказа, машину и активность рейса. GPS-окно начинается в ConfirmedAt и заканчивается текущим временем БД, пока действует доступ. Плановый LatestEnd не обрывает окно опоздавшего активного рейса.
- `IOrderDisputePort` меняет флаг под блокировкой заказа в транзакции вызывающего модуля и проверяет версию. Автозакрытие берёт ограниченную выборку по частичному индексу и перепроверяет срок и спор после блокировки Cargo и заказа. Миграция `20261210000200_OrderLifecycle` разрешает NULL в actor_id для системного закрытия. События Closed и Cancelled подходят существующему механизму отзыва Tracking.
- Для AB01 подключить `MapOrders()` и `AddOrderAutoCloseWorker()` вместе с уже подготовленными регистрациями, применить обе миграции, связать реальные порты через общий PostgresUnitOfWork и проверить доставку событий до Tracking. Повторить сквозные сценарии с реальными Cargo, Trips, Fleet, Identity, Documents и Matching. A06 подключит порт споров к авторизации и хранению самих споров.

Тесты на PostgreSQL 17.5 и PostGIS 3.5.2 проверяют весь цикл и HTTP Location, чужой заказ, ETag и курсор истории. Проверены повтор погрузки и выгрузки, чужое доказательство, отмена с сохранением другого обязательства, смена версии рейса при пересчёте и параллельный повтор отмены по одному ключу. Ошибки имитируются после записей Trips и Cargo, а также на вставке в Outbox после записи заказа и истории. В тесте гонки отдельное соединение удерживает блокировку заказа с открытым спором до подтверждения ожидания Worker через `pg_stat_activity`. После разрешения спора два вызова автозакрытия фиксируют один переход. Доменный тест проверяет момент ровно через 72 часа и один тик до него. Отдельно проверены отзыв GPS-доступа при смене состояния и блокировке аккаунта, а также доступ после планового срока активного рейса.

SDK 10.0.301. Команды `dotnet --info` и `dotnet --list-runtimes` подтвердили shared runtimes .NET и ASP.NET Core 10.0.9. Для устранения описанных выше уязвимостей shared runtime по-прежнему требуется 10.0.16 или новее в поддерживаемой ветке. Системные компоненты на машине не менялись.

Финальные проверки A04.3

| Проверка | Результат |
|---|---|
| Locked restore решения с включённым NuGet Audit | Успех |
| NuGet Audit, включая транзитивные пакеты | Уязвимые пакеты не обнаружены |
| Release build решения | 0 предупреждений, 0 ошибок |
| Полный набор Orders с Docker PostgreSQL/PostGIS | 52 прошли, 0 ошибок, 0 пропусков |
| `git diff --check` и отдельная проверка неотслеживаемых файлов | Ошибок пробельных символов нет |

## Файлы

- `Directory.Packages.props`, Identity.Adapters.csproj и lock-файлы Identity.Adapters/Identity.Tests; два актуализированных lock-файла Trips.
- `WayCargo.slnx`: Domain/Application/Adapters и тесты Orders.
- `src/Modules/Orders/WayCargo.Orders.Domain`: сохранённый первый срез, дополнительная проверка времени в TransportApplication.
- `src/Modules/Orders/WayCargo.Orders.Application`: команды, запросы, обслуживание сроков, порты и события.
- `src/Modules/Orders/WayCargo.Orders.Adapters`: схема/миграция, хранилище, общий scope, HTTP/OpenAPI и DI/worker.
- `tests/WayCargo.Orders.Tests`: исходные доменные тесты, регрессия времени, SQL-фикстура, конкурентные и HTTP-тесты; csproj/lock.
- Этот отчёт. Локальный AGENTS.md остаётся исключённым из Git. Commit, push и merge не выполнялись.
