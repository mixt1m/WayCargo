# WayCargo

WayCargo подбирает попутный груз для конкретного рейса по России. Перевозчик видит, где добавить погрузку и выгрузку, успеет ли выполнить прежние обязательства, как изменятся свободная вместимость, время и прибыль. На один груз могут откликнуться несколько перевозчиков. Отправитель выбирает одного по фиксированной цене в RUB. Проект предназначен для закрытой демонстрации на синтетических данных.

## Состояние на 08.12.2026

В базовой ветке есть решение .NET 10, API Host, четыре проекта BuildingBlocks, общие настройки сборки, lock-файлы и каталоги модулей. Контракты пока описаны в Markdown. Worker, Migrator, Compose, рабочие экраны и бизнес-сценарии предстоит реализовать. Локальная ветка `feature/b00-geoapify-verification`, коммит `80b778b`, содержит ADR-002, отчёт, сценарий smoke и синтетические фикстуры. Прочитать отчёт до интеграции можно через `git show 80b778b:docs/geo/verification.md`.

## Запуск существующего каркаса

Из корня клона с SDK по `global.json` и доступом к NuGet для восстановления и аудита:

```powershell
dotnet restore WayCargo.slnx --locked-mode
dotnet build WayCargo.slnx -c Release --no-restore
dotnet run --project src/Host/WayCargo.Api --launch-profile http
```

В профиле Development спецификация оболочки доступна на `http://localhost:5258/openapi/v1.json`. Для будущей сквозной демонстрации A добавляет общий Compose, миграции и синтетические данные, B подключает Worker и карту.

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
