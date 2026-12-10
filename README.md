# WayCargo

WayCargo подбирает попутный груз для конкретного рейса по России. Перевозчик видит, где добавить погрузку и выгрузку, успеет ли выполнить прежние обязательства, как изменятся свободная вместимость, время и прибыль. На один груз могут откликнуться несколько перевозчиков. Отправитель выбирает одного по фиксированной цене в RUB. Проект предназначен для закрытой демонстрации на синтетических данных.

## Состояние A00

В базовой ветке уже были модули A01–A06 и B00–B06, каркасы API и Worker, BuildingBlocks, контракты v1, общая транзакция PostgreSQL, Outbox/Inbox и проекции A03. A00 добавляет общую инфраструктуру запуска и проверки. Порядок запуска, параметры окружения и операции над проекциями описаны в [инструкции A00](docs/infrastructure.md).

## Запуск API из SDK

Из корня клона с SDK по `global.json` и доступом к NuGet для восстановления и аудита:

```powershell
dotnet restore WayCargo.slnx --locked-mode
dotnet build WayCargo.slnx -c Release --no-restore
dotnet run --project src/Host/WayCargo.Api --launch-profile http
```

В профиле Development спецификация оболочки доступна на `http://localhost:5258/openapi/v1.json`. Для готовности API требуется строка подключения `ConnectionStrings__Postgres` и база после запуска Migrator.

## Документация и ближайшая работа

Для подключения A03 хост передаёт секцию `Mongo` с `ConnectionString`, `Database` и `OperationTimeout` в `AddMongoProjections`. Worker регистрирует `AddRabbitMqMessaging` и `AddMongoProjectionConsumer`. При подключении consumer создаёт индексы и слушает очередь `waycargo.mongo-projections-v1`. Метрики публикуются через `WayCargo.Projections`.

Для перестроения оставьте consumer включённым и вызывайте `ProjectionRebuild.RunBatchAsync` с одним идентификатором запуска до результата `true`. После создания пустой базы или восстановления из копии используйте новый идентификатор запуска. Для повторной обработки после устранения причины сбоя `ProjectionDeadLetterReplay.ReplayOneAsync` возвращает одно сообщение из DLQ только в очередь проекций.

Интеграционные тесты `A03ProjectionTests` используют `WAYCARGO_TEST_POSTGRES` и `WAYCARGO_TEST_MONGO`. Для теста с отключениями дополнительно задайте `WAYCARGO_A03_TEST_RABBITMQ`, `WAYCARGO_A03_MONGO_CONTAINER` и `WAYCARGO_A03_RABBIT_CONTAINER` для выделенных тестовых контейнеров. Тест приостанавливает MongoDB и перезапускает RabbitMQ.

- [ТЗ 2.1](FreightPlatform_TZ_Architecture_v2.1.md) определяет сценарии, правила, данные, API, испытания и очередь работ A/B (§17).
- [Контракты v1](docs/api/module-contracts.md) задают сигнатуры, снимки, права, ошибки и транзакционные условия для независимой разработки.
- Причины решений описаны в ADR по [границам модулей](docs/adr/0001-module-boundaries.md), [отбору кандидатов](docs/adr/0003-matching.md), [укладке](docs/adr/0004-packing.md) и [подтверждению отклика](docs/adr/0006-application-approval.md). ADR-002 поставляется веткой B00.
- [Редакция 2.0](FreightPlatform_TZ_Architecture_v2.0.md) сохранена для истории.

| Разработчик | Ответственность | Следующий срез после согласования спецификации |
|---|---|---|
| A | Identity, Cargo, Orders с откликами, Documents, Notifications, Reviews, Administration, API, Migrator, общая инфраструктура, CI и интерфейс отправителя | Общие типы обмена и каркас проверок, затем контракты A и двойники |
| B | Fleet, Trips, Routing, Matching, Packing, Tracking, Worker, Geoapify, PostGIS, кеш Redis, карта, интерфейс перевозчика и измерения алгоритмов | Контракты B и двойники, завершение B00, затем Fleet/Routing и эталонные задачи Packing |

Первый общий результат — два перевозчика откликаются на один опубликованный груз, подтверждение создаёт единственный заказ и меняет только план победителя. Для этой проверки нужны реальный PostgreSQL и независимые соединения. Общие файлы, порядок интеграции и критерии дальнейшей приёмки перечислены в ТЗ.
