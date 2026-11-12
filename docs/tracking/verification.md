# B06 Tracking

Реализация опирается на §7, §11, §15–17 ТЗ 2.1 и контракты v1 Orders, Trips и Identity.

## Сервер

- `POST /api/v1/trips/{tripId}/gps/batches` принимает JSON `{ "samples": [...] }`. Каждая точка содержит `clientSampleId`, `recordedAt` в UTC, `latitude`, `longitude`, `accuracyMeters` и необязательные `speedMetersPerSecond`, `headingDegrees`. Лимиты — 100 точек и 32 КиБ. Ответ содержит `inserted` и `duplicates`. Повтор использует исходные идентификаторы точек. Первый принятый образец фиксирует содержимое для пары `(tripId, clientSampleId)`.
- `GET /api/v1/orders/{orderId}/tracking/latest` возвращает `position`, `isStale` и `staleAfterSeconds`. Если глобальный latest находится в будущем или вне разрешённого интервала, запрос ищет в истории самую свежую допустимую точку по `(recorded_at, id)`. При пустой истории в рамках окна позиция отсутствует.
- `GET /api/v1/orders/{orderId}/tracking/history?limit=50&cursor=…` возвращает историю от новых точек к старым в пределах окна доступа, с непрозрачным курсором и максимумом 100 точек. Оба GET отправляют `Cache-Control: no-store`. Чужой заказ скрывается за 404.
- SignalR `/hubs/tracking`, серверный поток `WatchOrder(orderId)`, отправляет начальный снимок и изменения позиции или признака устаревания. На одном подключении разрешён один поток, на экземпляре API одновременно до 1000. При отсутствии событий состояние проверяется с заданным интервалом. Перед передачей координат политика проверяется повторно. При временной ошибке потока карта убирает позицию и повторяет подписку через 5 секунд на доступном соединении. При отзыве поток завершается, а карта убирает позицию и прекращает попытки. Межпроцессных групп по trip ID и рассылки GPS через брокер нет.
- `TrackingDbContext` владеет миграцией и журналом в схеме `tracking`. PostGIS хранит `geography(Point,4326)` в порядке longitude/latitude на входе SQL. Пакет выполняет параметризованный INSERT с дедупликацией и условным UPSERT latest по `(recorded_at, id)` в одном выражении. Очистка Worker удаляет просроченные строки из обеих таблиц по `recorded_at` ограниченными порциями. Авторизация чтения сразу учитывает границу хранения.
- Параметры секции `Tracking` — `StaleAfterSeconds=60`, `RetentionDays=30`, `FutureToleranceSeconds=30`, `CleanupIntervalSeconds=3600`, `CleanupBatchSize=5000`, `SubscriptionPollSeconds=2`, `BatchesPerMinute=30`. Ограничение пакетов действует на пользователя в экземпляре API. Worker активирует очистку после регистрации общего `NpgsqlDataSource`.

## Подключение с A

1. В общем Migrator выполнить `TrackingDbContext` после установки PostGIS. `TrackingRegistration.ConfigureDatabase` задаёт таблицу истории `tracking.__ef_migrations`. В HTTP и Worker передавать одинаковую секцию `Tracking`.
2. В API после регистрации авторизации и реальных `ICurrentActor`, `IActorReader`, `ITripSnapshotReader`, `IOrderReadService`, `ITrackingAccessPolicy` и `NpgsqlDataSource` вызвать `AddTrackingStorage(options).AddTrackingEndpoints()`, затем `MapTracking()`. Подключить общий `WireJson.Configure` для HTTP и `DescribeTracking("Bearer")` к OpenAPI со схемой Bearer хоста. Identity/Orders/Trips отвечают за авторитетное решение об участниках, активном рейсе и временном окне.
3. Передавать типизированные `OrderChanged`, `TripChanged`, `UserSuspended` в `TrackingSubscriptions.Observe` каждого экземпляра API через согласованное подключение событий A. Для WebSocket JWT разрешить чтение `access_token` только на пути `/hubs/tracking`. При настройке журналов, прокси и трассировки исключить query-токены и тела запросов и ответов с GPS.
4. В клиентской оболочке при активном рейсе смонтировать `DriverTracking`, в карточке разрешённого заказа — `OrderTrackingMap`. Компоненты принимают функцию получения актуального access token и идентификаторы оболочки. Карта использует `RoutingMap` и отдельный браузерный ключ тайлов. Очередь в памяти ограничена 300 точками, при переполнении отбрасываются старые. Остановка, смена рейса и закрытие вкладки очищают очередь. В штатном режиме отправка происходит примерно каждые 10 секунд, когда браузер предоставил новые точки.
5. Для **AB01** остаются реальные порты A для назначения, общий транзакционный scope и Outbox/Inbox, затем гонки выбора и проверка восстановления. Для **AB02** остаётся сквозная проверка Tracker с реальным Orders/Identity, отзывом по событиям, JWT/HTTPS, обеими ролями и общей веб-оболочкой. Переходы погрузки и выгрузки уже используют в Trips существующий `ITripOrderLifecyclePort`. Orders должен вызывать его внутри общей транзакции перехода.

## Воспроизведение

Для PostgreSQL/PostGIS использовать отдельную тестовую базу с расширением PostGIS. Интеграционные тесты сами применяют миграцию Tracking. Установить `WAYCARGO_TRACKING_TEST_POSTGRES` в строку подключения к этой базе. Без переменной тесты базы пропускаются.

```powershell
dotnet restore WayCargo.slnx --locked-mode
dotnet build WayCargo.slnx -c Release --no-restore
dotnet test tests/WayCargo.Tracking.Tests -c Release --no-build

$env:WAYCARGO_TRACKING_LOAD = '1'
dotnet test tests/WayCargo.Tracking.Tests -c Release --no-build --filter FullyQualifiedName~TrackingLoadTests --logger 'console;verbosity=detailed'
```

Сценарий нагрузки создаёт 1 000 000 синтетических точек по 5 000 рейсов, выполняет 20 прогревочных запросов на профиль и затем отправляет пачки по 100 точек в течение 5 секунд. На каждом профиле запись идёт в один новый рейс через Kestrel. Измеряется круговой HTTP-запрос от тестового клиента, включая ответ. Аутентификация и внешние порты в этом стенде тестовые, PostGIS и HTTP настоящие. Повторять на отдельной чистой базе для сопоставимого исходного объёма.

Для браузерной регрессии из корня репозитория запустить:

```powershell
Push-Location tests/WayCargo.Tracking.Web.Tests
npm ci
npx playwright install chromium
npm test
Pop-Location
```

Для запуска с установленным Chrome вместо загрузки Chromium задать `WAYCARGO_BROWSER_CHANNEL=chrome`. Тест отправляет две ошибки потока поверх одного WebSocket, проверяет повторную подписку, получение свежего снимка и прекращение попыток после отказа в доступе. После точечных исправлений Release-сборка, восемь тестов Tracking на PostgreSQL/PostGIS и браузерная регрессия прошли. Гонка завершения рейса с записью GPS и масштабирование массовых подписок остаются на AB01/AB02.

Локальный прогон выполнен на Windows с .NET SDK 10.0.301, Ryzen 7 8845HS и PostgreSQL 17.5/PostGIS 3.5 в Docker Desktop.

| Цель, RPS | Факт, RPS | Запросы | Ошибки | p50, мс | p95, мс | p99, мс |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 10 | 10,2 | 50 | 0 | 12,14 | 15,45 | 31,71 |
| 50 | 50,1 | 250 | 0 | 9,46 | 13,82 | 53,11 |
| 100 | 99,9 | 500 | 0 | 8,01 | 14,53 | 75,51 |

Полная Release-проверка решения с PostgreSQL/PostGIS и Redis дала 147 пройденных тестов. Нагрузочный тест запускался отдельно. TypeScript прошёл строгую проверку в отдельном стенде с TypeScript 7.0.2, React 19.3.1, React Leaflet 5.0.0 и SignalR 10.0.11. Два сценария Chromium/Playwright на временном стенде с синтетическими координатами и ответами проверили отказ разрешения, повтор после 503 с тем же ID, остановку передачи, переподключение карты и снятие позиции после отзыва. Полный ScaleTest §15, нагрузка массовых SignalR-подписок, проверка общего auth/Orders и реальная мобильная геолокация остаются за пределами этого прогона. Geoapify не вызывался.
