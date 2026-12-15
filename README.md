# WayCargo

WayCargo подбирает попутный груз для конкретного рейса по России. Перевозчик видит, где добавить погрузку и выгрузку, успеет ли выполнить прежние обязательства, как изменятся свободная вместимость, время и прибыль. На один груз могут откликнуться несколько перевозчиков. Отправитель выбирает одного по фиксированной цене в RUB. Проект предназначен для закрытой демонстрации на синтетических данных.

## Состояние интеграции

API и Worker подключают бизнес-модули, общие транзакции PostgreSQL, Outbox/Inbox и RabbitMQ. В AB01.3 добавлены компактный каталог перевозчика, хронология заказа с MongoDB, фоновая очистка объектов Documents и инвалидация рекомендаций Matching по событиям Fleet и Trips. Outbox подтверждает публикацию после маршрутизации во все обязательные очереди. Порядок запуска и ограничения закрытой демонстрации описаны в [инструкции по инфраструктуре](docs/infrastructure.md).

## Запуск API из SDK

Из корня клона с SDK по `global.json` и доступом к NuGet для восстановления и аудита:

```powershell
dotnet restore WayCargo.slnx --locked-mode
dotnet build WayCargo.slnx -c Release --no-restore
dotnet run --project src/Host/WayCargo.Api --launch-profile https
```

В профиле Development спецификация API доступна на `https://localhost:7010/openapi/v1.json`. Перед стартом выполните Migrator и задайте [конфигурацию API](docs/infrastructure.md#конфигурация-api).

## Документация и ближайшая работа

Основа frontend находится в `frontend/`. [Запуск и архитектура](docs/frontend/architecture.md) описывают вход, сессию, кабинеты ролей, генерацию типов и проверки. Для новых страниц используйте [дизайн-систему WayCargo](docs/frontend/design-system.md).

В [руководстве по frontend](docs/api/frontend-integration.md) приведены команды генерации TypeScript, порядок работы с браузерной сессией, Matching, документами и SignalR. Следующий этап включает интерфейсы ролей, карту и сквозные браузерные проверки. AB02 охватывает нагрузочные измерения. Базу для показа заполняет [команда демонстрационных данных](docs/infrastructure.md#демонстрационные-данные). Для реального Geoapify используйте [отдельный smoke](docs/geo/verification.md#smoke-для-api-и-worker).

Для подключения A03 хост передаёт секцию `Mongo` с `ConnectionString`, `Database` и `OperationTimeout` в `AddMongoProjections`. Worker регистрирует `AddRabbitMqMessaging` и `AddMongoProjectionConsumer`. При подключении consumer создаёт индексы и слушает очередь `waycargo.mongo-projections-v1`. Метрики публикуются через `WayCargo.Projections`.

Для перестроения оставьте consumer включённым и вызывайте `ProjectionRebuild.RunBatchAsync` с одним идентификатором запуска до результата `true`. После создания пустой базы или восстановления из копии используйте новый идентификатор запуска. Для повторной обработки после устранения причины сбоя `ProjectionDeadLetterReplay.ReplayOneAsync` возвращает одно сообщение из DLQ только в очередь проекций.

Интеграционные тесты `A03ProjectionTests` используют `WAYCARGO_TEST_POSTGRES` и `WAYCARGO_TEST_MONGO`. Для теста с отключениями дополнительно задайте `WAYCARGO_A03_TEST_RABBITMQ`, `WAYCARGO_A03_MONGO_CONTAINER` и `WAYCARGO_A03_RABBIT_CONTAINER` для выделенных тестовых контейнеров. Тест приостанавливает MongoDB и перезапускает RabbitMQ.

- [ТЗ 2.1](FreightPlatform_TZ_Architecture_v2.1.md) определяет сценарии, правила, данные, API, испытания и очередь работ A/B (§17).
- [Дополнение 2.3](FreightPlatform_TZ_Amendment_v2.3.md) фиксирует редактирование рейсов, гибкий финиш с сохранением обязательных точек, начало и досрочное завершение рейсов (R05.1.1–R05.1.4).
- [Дополнение 2.4](FreightPlatform_TZ_Amendment_v2.4.md) фиксирует отображение грузовых мест и подготовку черновика описания в R07.2. [Подключение и smoke GigaChat](docs/cargo/gigachat.md)
- [Контракты v1](docs/api/module-contracts.md) задают сигнатуры, снимки, права, ошибки и транзакционные условия для независимой разработки.
- Причины решений описаны в ADR по [границам модулей](docs/adr/0001-module-boundaries.md), [Geoapify](docs/adr/0002-geoapify.md), [отбору кандидатов](docs/adr/0003-matching.md), [укладке](docs/adr/0004-packing.md) и [подтверждению отклика](docs/adr/0006-application-approval.md).
- [Редакция 2.0](FreightPlatform_TZ_Architecture_v2.0.md) сохранена для истории.
