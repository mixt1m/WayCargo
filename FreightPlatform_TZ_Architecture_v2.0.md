# FreightPlatform — техническое задание и архитектурный проект

> **Архив.** С 08.12.2026 действует [ТЗ WayCargo 2.1](FreightPlatform_TZ_Architecture_v2.1.md). Ниже сохранена редакция 2.0 для истории проекта и воспроизведения исходных наблюдений B00.

**Версия:** 2.0-draft · **Дата:** 06.12.2026 · **Команда:** два разработчика · **Статус:** проект для проверки сеньором; архитектурный baseline, не реализованное и не протестированное ПО.

> Документ развивает исходное согласованное ТЗ. Все требования исходного ТЗ сохранены. Дополнительные бизнес-правила, пороги и целевые показатели ниже являются предложениями (ADR/ASSUMPTION), а не подтвержденными фактами. «Готово» означает выполненные критерии приемки, а не только наличие классов. Ни одна проверка, влияющая на безопасность груза, не может молча пропускаться. При отсутствии необходимых данных выводится «не проверено», а автоматическое подтверждение блокируется. Не обещается абсолютная оптимальность упаковки, отсутствие ошибок или соответствие всем транспортным нормам без испытаний и определения юрисдикции.

### Изменения 2.0 относительно 1.1

- Scope: закрытый demo; production deployment requirements separated from mandatory code/test quality.
- Geoapify selected based on actual smoke; previous self-host GIS decision superseded. No GIS Docker services/data imports. React Leaflet replaces MapLibre; concrete endpoint, DTO, integration configuration, fixtures and acceptance cases in §8.
- Scale readiness is independent of real free quota; load tests use controlled mock HTTP provider with real PostgreSQL/PostGIS, MongoDB, Redis, RabbitMQ. Preserve real Demo quota and legal guards. Keep all previously agreed functionality and both ownership tracks; unresolved product/GPS/physical rules remain OPEN.

## 0. Согласованные решения и навигация

### 0.1 Решения команды от 06.12.2026

| Параметр | Статус | Решение |
|---|---|---|
| География | CONFIRMED | Вся Россия; Geoapify, без локального импорта карт |
| Цена | CONFIRMED | Назначает отправитель |
| Назначение водителя | CONFIRMED | Водитель подает запрос, отправитель подтверждает |
| Подбор | CONFIRMED | Один новый груз за одну рекомендацию, учитываются все существующие обязательства |
| Грузы | CONFIRMED | Любые типы, включая нестандартные; проверка и допустимость зависят от геометрии, оборудования и правил безопасности |
| Автомобили | CONFIRMED | Все типы грузового транспорта; автоматический допуск требует поддерживаемой модели и верифицированных параметров |
| Оплата | CONFIRMED | Вне платформы; никаких платежных API, кошельков, эскроу и платежных статусов |
| GPS | OPEN | Согласовать непрерывность и источник; рекомендуемый первоначальный вариант — веб-трекинг с честным статусом актуальности |
| Репозиторий | CONFIRMED | GitHub, один общий monorepo |
| Назначение проекта | CONFIRMED | Закрытая демонстрация навыков сеньору; публичного запуска и реальных перевозок не будет |
| GIS | SELECTED / SMOKE PASSED | Geoapify (6 API проверены), React Leaflet, PostGIS + NetTopologySuite; без собственных GIS-серверов |
| Модель производительности | CONFIRMED | Проектировать бизнес-логику как масштабируемую; в расчетных нагрузочных тестах считать внешний GIS достаточной мощности, не привязывать алгоритм к бесплатному лимиту |

**Не согласовано:** монопольный резерв 15 минут и один ожидающий запрос на рейс; отсутствие торга; RUB как единственная валюта; правила отказа, оплаты вне сервиса, ручной проверки, ограничения рабочего времени водителя, критерии юридического допуска, источники GPS, параметры нагрузки и набор контрольных адресов/маршрутов. Далее такие детали обозначены как PROPOSED/OPEN. Поддержка всех типов не равна гарантии автоматического безопасного размещения произвольной формы. Нельзя скрывать непроверенную физику за ручным флагом или выдавать незавершенный объем за окончательное ТЗ.

### 0.2 Навигация

1. [Продукт и границы](#1-продукт-и-границы)
2. [Бизнес-правила](#2-бизнес-правила)
3. [Архитектура и границы модулей](#3-архитектура-и-границы-модулей)
4. [Структура репозитория и зависимости](#4-структура-репозитория-и-зависимости)
5. [Модули и классы](#5-модули-и-классы)
6. [Хранилища и схема данных](#6-хранилища-и-схема-данных)
7. [Контракты HTTP и событий](#7-контракты-http-и-событий)
8. [Карты и маршрутизация](#8-карты-и-маршрутизация)
9. [Алгоритм подбора](#9-алгоритм-подбора)
10. [3D-упаковка и безопасность загрузки](#10-3d-упаковка-и-безопасность-загрузки)
11. [Транзакции и конкуренция](#11-транзакции-и-конкуренция)
12. [Frontend и UX](#12-frontend-и-ux)
13. [Подключение технологий и запуск](#13-подключение-технологий-и-запуск)
14. [Безопасность и приватность](#14-безопасность-и-приватность)
15. [Производительность и эксплуатация](#15-производительность-и-эксплуатация)
16. [Тестирование и приемка](#16-тестирование-и-приемка)
17. [Разделение работы и Git](#17-разделение-работы-и-git)
18. [Этапы, ADR, риски, вопросы](#18-этапы-adr-риски-вопросы)
19. [Источники](#19-источники)

## 1. Продукт и границы

### 1.1 Цель

Платформа сопоставляет предложение грузов с планируемыми маршрутами водителей. Основная ценность — увеличение загрузки автомобиля попутными заказами без нарушения ограничений маршрута, временных окон и физической безопасности груза. Отправитель получает предсказуемую перевозку и подтверждаемую историю доставки.

**Два профиля эксплуатации:** Demo — локальный Docker Compose, синтетические данные, реальный Geoapify для smoke/E2E, без HA, публичной инфраструктуры и реальных персональных данных. ScaleTest — тот же код, реальная PostgreSQL/PostGIS/Mongo/Redis/RabbitMQ, управляемый HTTP stub/replay GIS с реалистичными ответами, задержками и ошибками; тестируем производительность собственного решения без обращения к платному или бесплатному API под нагрузкой. Целевая архитектура не обещает подтвержденную production capacity; любое заявление о пропускной способности сопровождается измерениями. Дополнительные production-гейты из документа — дорожная карта, а не условия защиты учебного проекта. Бизнес-инварианты, безопасность доступа, конкуренция, физические модели и прозрачность ошибок обязательны в Demo и ScaleTest одинаково.

### 1.2 Роли и сценарии

| Роль | Возможности | Не имеет права |
|---|---|---|
| Shipper | Регистрация, профиль, черновик/публикация груза, согласование водителя, отмена по правилам, история, документы, трекинг своего груза, оценка и спор | Чужие заявки, чужие документы, чужой GPS, назначение статуса за водителя |
| Driver | Профиль и проверка документов, автомобили, создание рейса, поиск/ранжирование, заявка на перевозку, подтвержденный план, статусы и GPS | Чужие рейсы, изменение груза, подтверждение от имени отправителя |
| Administrator | Модерация, блокировки, документы, споры, аудит, исключительные действия с причиной | Незаметная подмена истории, доступ без аудита, обход физических ограничений |
| System | Проекции, фоновые вычисления, истечение резервов, уведомления, технические статусы | Произвольные бизнес-переходы без соответствующей команды |

Один пользователь может иметь обе бизнес-роли (предложение), но не может самостоятельно присвоить Admin. Админ — отдельные защищенные учетные записи с MFA. Организации, диспетчеры и многопользовательские перевозчики — будущая модель, если тимлид подтвердит.

### 1.3 Функциональный объем релиза

Обязательно: Identity; Cargo; Fleet; Trips; Routing; Matching; Packing; Orders; Tracking; Documents; Notifications; Reviews; Administration. Поиск одного попутного заказа и повторный поиск после принятия обеспечивают многозаказный рейс; одновременная оптимизация комбинаций N заказов — отдельное расширение, не заменяет проверку всех уже принятых заказов. В релизе обязателен расчет дополнительного расстояния, времени, порядка остановок, свободных веса/объема и предварительной прибыли; все исходные ограничения упаковки включая двери, штабелирование, доступ при выгрузке и оси.

Без согласования не включать прием денег, эскроу, налоговые счета, страхование, электронную подпись, платные карты, чат, автоматическую диспетчеризацию всего автопарка, нативные приложения. Цена устанавливается отправителем; оплата только вне платформы. Для оценки прибыли нужна опубликованная цена и модель расходов; отсутствие расходных данных отображать как неизвестную прибыль, не как ноль. Billing и платежные статусы не реализуются. Публичная эксплуатация не планируется. Для защиты требуется выполнение согласованных функциональных критериев, тесты, демонстрация и прозрачный список ограничений; production/юридические гейты описаны только на случай изменения scope.

### 1.4 Термины

- CargoListing — опубликованное предложение перевозки, не заказ и не объект маршрута.
- CargoItem — отдельное грузовое место или однородная группа с индивидуальными размерами и количеством; при упаковке группа разворачивается в места с устойчивыми ID.
- Trip — план движения конкретного автомобиля с упорядоченными остановками; одновременно может содержать несколько заказов.
- Order — согласование и жизненный цикл перевозки одной заявки конкретным водителем в конкретном рейсе.
- Recommendation — рассчитанное предложение изменения плана рейса, не резервирование и не гарантия доставки.
- RoutePlan — версионированный маршрут, остановки, ETA, геометрия, параметры расчета.
- PackingPlan — версионированный план размещения по этапам рейса.
- Source of truth (SoT) — PostgreSQL. Mongo и Redis не дают права принимать необратимые бизнес-решения.

## 2. Бизнес-правила

### 2.1 Общие инварианты

ID — UUID (предпочтительно UUIDv7, генерировать в приложении), UTC `DateTimeOffset`, в БД `timestamptz`; время ввода сохраняет IANA zone id для отображения и корректной обработки переходов DST. Веса и размеры — целые граммы и миллиметры (`long`, checked arithmetic, объем при необходимости decimal/BigInteger); расстояния — метры, длительность — секунды, деньги — decimal и ISO 4217 currency, никогда float. API JSON не передает непредставимые JS числа; большие целые/денежные суммы сериализуются строками. Геокоординаты WGS84 (EPSG:4326), долгота/широта в GeoJSON `[lon,lat]`; в DTO именованные `latitude`, `longitude`. Не путать грузоподъемность, массу пустой машины и максимально разрешенную полную массу.

- Время окончания каждого окна больше начала; прибытие до окна означает ожидание; согласовать, должна ли операция завершаться до конца окна (по умолчанию да).
- Груз не разделяется между машинами (предложение). Для партии с разными местами описывается каждое уникальное сочетание параметров, суммарные вес/объем производные.
- Цена назначается отправителем. Предложение: положительная фиксированная цена в RUB обязательна при публикации; отсутствие торга и нулевая цена требуют согласования. Цена, характеристики и координаты фиксируются снимком в заказе. Существенные изменения опубликованной заявки до резерва повышают версию и инвалидируют рекомендации; после резерва редактирование заблокировано до отмены/переоформления.
- Автомобиль принадлежит водителю; проверка документов и технической готовности предшествует активному рейсу. Изменение спецификации машины с активными обязательствами запрещено или отдельная процедура перепланирования.
- У рейса только один активный подтвержденный план; нельзя принять новый груз, изменяющий зафиксированные обязательства или уже выполненные остановки. Один автомобиль не может иметь пересекающиеся активные рейсы (предложение).
- Пользователь заблокирован — новые команды запрещены; уже выполняемые перевозки обрабатывает администратор, не удалять автоматически.

### 2.2 Жизненный цикл заявки и заказа

Раздельные автоматы состояний. Публичный статус исходного ТЗ выводится из них; не хранить три независимых конфликтующих статуса.

CargoListing: `Draft -> Published -> Reserved -> Assigned -> Completed`; `Published -> Cancelled`, `Reserved -> Published` при освобождении, `Published -> Expired`. После подтверждения отмена контролируется Order и освобождает груз только если физически не загружен и повторная публикация разрешена. `Draft`/`Expired` не видны водителю.

Order:

| Из | В | Кто / условие |
|---|---|---|
| нет | DriverFound | Driver: актуальная рекомендация, повторная проверка, атомарный резерв |
| DriverFound | Confirmed | Shipper: подтверждение до срока; пересчет и проверка версии, фиксация обязательства |
| DriverFound | Cancelled | Driver/Shipper отказ, System истечение резерва |
| Confirmed | Loaded | Driver: в точке загрузки, подтверждающие данные, план сверки; GPS не единственное доказательство |
| Loaded | InTransit | Driver: начало перевозки |
| InTransit | Delivered | Driver: подтверждение вручения/накладная, факт выгрузки |
| Delivered | Closed | Shipper: приемка; авто-закрытие только после согласования срока и процедуры спора |
| Confirmed | Cancelled | по политике до загрузки, обязательная причина |

`Loaded`/`InTransit` не переводятся обычной отменой; спор/инцидент с отдельным CaseStatus и управляемым восстановлением. Исправление ошибочного статуса — компенсирующее действие с автором и причиной; неизменяемая история. Невозможные переходы — HTTP 409. Публичное представление: Published — опубликован; DriverFound — найден водитель; Confirmed — подтвержден; Loaded — загружен; InTransit — в пути; Delivered — доставлен; Closed — закрыт; Cancelled — отменен. Время статуса берется с сервера, клиентское время отдельно для факта события.

Trip: `Draft -> Planned -> Active -> Completed`; `Draft/Planned -> Cancelled`; для Active — аварийное завершение через администратора с разрешением всех обязательств. Выполненные остановки immutable. Stop: Pending/Arrived/Completed/Skipped (Skipped только при отмененном обязательстве). Доставка не может быть раньше загрузки. У каждого грузового места принадлежность заказу, статус Onboard/NotLoaded/Unloaded фиксируется через остановку, а не GPS.

### 2.3 Подтверждение отправителем (согласовано), политика резерва и споры (предложение)

Водитель выбирает рекомендацию, сервер создает резерв на 15 минут; отправитель подтверждает. Пока резерв существует, он занимает capacity рейса (в первой реализации один неподтвержденный резерв на рейс, чтобы исключить конфликт планов). При отказе/истечении время освобождения определяется часами БД. Истечение проверяется и при подтверждении, и фоновым воркером; блокировать бесконечные резервы, ограничить частоту. В дальнейшем — заявки от нескольких водителей с выбором одного, требует другого автомата.

Спор: `Open -> UnderReview -> Resolved/Rejected`; стороны прикладывают доказательства, решение админа сохраняет причину и audit. Один отзыв на закрытый заказ от отправителя, оценка 1..5, текст с лимитом; водитель может ответить только после отдельного согласования. Рейтинг — производный агрегат, пересчитываемый при модерации.

## 3. Архитектура и границы модулей

### 3.1 ADR-001: модульный монолит

Один репозиторий, единый релиз и PostgreSQL кластер; независимые бизнес-модули с явно выделенными границами данных, отдельными схемами и API контрактами. Два исполняемых процесса из общей кодовой базы: `Freight.Api` (HTTP + SignalR) и `Freight.Worker` (очереди, matching, projections, expiration). Можно запускать несколько API/Worker реплик. В разработке — Docker Compose; в будущем независимые deployables только при измеримом bottleneck. Не называть отдельные контейнеры БД и воркера микросервисной бизнес-архитектурой.

```mermaid
flowchart LR
  Browser[Next.js web] --> API[Freight.Api]
  API --> PG[(PostgreSQL + PostGIS)]
  API --> Cache[(Redis)]
  API --> S3[(S3 compatible storage)]
  API --> Maps[Geoapify HTTP APIs]
  Worker[Freight.Worker] --> PG
  Worker --> MQ[(RabbitMQ)]
  Worker --> Mongo[(MongoDB read models)]
  Worker --> Cache
  Worker --> Maps
  API --> Mongo
  API --> Metrics[Prometheus / Grafana / logs]
  Worker --> Metrics
  Browser --> Tiles[React Leaflet + Geoapify tiles]
```

### 3.2 Правила Clean Architecture внутри модуля

Domain — чистые C# типы, агрегаты, value objects, доменные правила и события; не ссылается на EF, ASP.NET, RabbitMQ, Mongo, HTTP. Application — команды/запросы, handlers, orchestration, интерфейсы портов, проверки прав и транзакционные границы. Infrastructure — EF Core, Dapper, SQL, внешние HTTP, реализации портов, migrations. Presentation (Endpoints) — транспорт, mapping DTO, auth policy, ProblemDetails. Contracts — минимальные версионированные межмодульные интерфейсы и DTO. Контроллеры/handlers не обращаются напрямую к DbContext другого модуля. Не передавать EF entity, IQueryable, DbContext, internal domain types наружу. Доменный код не превращать в набор публичных setters.

Направления project reference: `Application -> Domain + Contracts + SharedKernel`; `Infrastructure -> Application + Domain + Contracts`; `Endpoints -> Application + Contracts`; `Api/Worker -> composition roots`; модуль может ссылаться лишь на чужой `Contracts` и общие примитивы. Domain других модулей недоступен. Cross-module циклы на уровне операций запрещены; синхронные контракты только когда нужны текущие данные или одна транзакция, остальное через события. Не создавать «Common» с чужой бизнес-логикой. CQRS без отдельной БД на каждый query; EF для изменения агрегатов, Dapper для сложных измеренных read queries; simple EF projection/AsNoTracking для остальных. Не нужен generic repository поверх EF; repository на агрегат там, где он оправдан.

### 3.3 Владение и зависимости

| Модуль | Владелец данных | Входящие запросы/события | Исходящие зависимости |
|---|---|---|---|
| Identity | identity | регистрация, права, профили | Documents verification contract по необходимости |
| Cargo | cargo | create/publish/revise, reserve/assign | Identity read; Routing geocoder; Documents read |
| Fleet | fleet | vehicles/verification | Identity read; Documents read |
| Trips | trips | route plans/stops/capacity holds | Fleet spec, Routing; Orders координирует изменение плана |
| Routing | routing | geocode, route, matrix | внешние провайдеры |
| Matching | matching | jobs, recommendations | Cargo query, Trips/Fleet snapshots, Routing, Packing |
| Packing | pure library/module | геометрическая проверка | только input DTO, без БД/HTTP |
| Orders | orders | резерв, подтверждение, lifecycle | Cargo/Trips transactional ports, Fleet/Identity validation, Matching recommendation read |
| Tracking | tracking | GPS ingestion, history | Orders/Trips permission/snapshot |
| Documents | documents | upload/scan/authorize | Identity, object storage; policy lookup target module |
| Notifications | notifications | events, notification read | event bus, recipient/channel adapter |
| Reviews | reviews | closed order, review | Orders read |
| Administration | admin | disputes, audited actions | module command contracts (не прямой update БД) |

Identity не должен импортировать Documents если Documents импортирует Identity Application: зависимости только contracts; проверка actor передается через SharedKernel `ICurrentActor`. Документы не определяют бизнес-право владельца чужого модуля самостоятельно: зарегистрированные resource authorizers. Orders — единственный координатор согласованного изменения Cargo + Trips + Order. Matching только вычисляет, не назначает груз. Прямые SQL join между схемами в обычном модульном репозитории запрещены; для геопоиска matching имеет свою проекцию, для критической проверки использует authoritative contracts. Все проекции eventual consistency; UI показывает `asOf`.

## 4. Структура репозитория и зависимости

```text
freight-platform/
  README.md                       # быстрый старт, ссылки на docs
  .editorconfig
  .gitignore
  .env.example
  global.json                     # pin .NET 10 SDK
  Directory.Build.props
  Directory.Packages.props        # central package management
  FreightPlatform.slnx
  src/
    Hosts/Freight.Api/
    Hosts/Freight.Worker/
    Hosts/Freight.Migrator/
    BuildingBlocks/Freight.SharedKernel/
    BuildingBlocks/Freight.Application.Abstractions/
    BuildingBlocks/Freight.Infrastructure.Messaging/
    BuildingBlocks/Freight.Infrastructure.Persistence/
    Modules/
      Cargo/
        Freight.Cargo.Domain/
        Freight.Cargo.Application/
        Freight.Cargo.Infrastructure/
        Freight.Cargo.Contracts/
        Freight.Cargo.Endpoints/
      Identity/ ...               # тот же шаблон по необходимости
      Fleet/ ...
      Trips/ ...
      Routing/ ...
      Matching/ ...
      Packing/Freight.Packing.Core/
      Orders/ ...
      Tracking/ ...
      Documents/ ...
      Notifications/ ...
      Reviews/ ...
      Administration/ ...
  web/
    app/                          # Next.js App Router
    features/                     # identity,cargo,fleet,trips,matching,orders,...
    shared/api/generated/
    shared/ui/
    shared/map/
    tests/
  tests/
    Architecture.Tests/
    Unit/                         # по модулю
    Integration/                  # по модулю
    Contracts/
    EndToEnd/
    Load/                         # k6 scripts + scenarios
  deploy/
    compose.yaml
    compose.scaletest.yaml         # HTTP provider emulator only, synthetic workloads
    docker/
    prometheus/
    grafana/
    scripts/                      # bootstrap, migrate, seed, backup, restore
  docs/
    architecture.md
    adr/
    api/openapi.json
    events/
    runbooks/
    test-data/
  .github/
    workflows/ci.yml
    CODEOWNERS
    pull_request_template.md
```

Для простого модуля допустимо объединить Endpoints с Infrastructure в один адаптер assembly при сохранении зависимости Domain/Application и публичного Contracts; не плодить пустые проекты. Зафиксировать единый шаблон до первой фичи. Пример Cargo.Application: `Commands/CreateCargo`, `Commands/PublishCargo`, `Queries/GetCargo`, `Ports/ICargoRepository.cs`, `Authorization/`, `Mapping/`. Один use case — command/query, handler, validator, tests. Handlers подключаются через явный DI или генератор регистрации; не обязательно покупать MediatR или добавлять лицензионный риск. CQRS не требует MediatR: свои маленькие `ICommandHandler<T,R>` и `IQueryHandler<T,R>` + pipeline validation/authorization/transaction/telemetry. Не делать свой большой фреймворк.

### 4.1 Building blocks

`Entity<TId>`, `AggregateRoot<TId>`, `IDomainEvent`, `Result<T>`, `Error(Code,Message)`, `IClock` (TimeProvider), `ICurrentActor`, `PageRequest`, `Page<T>`, `Money`, `GeoPoint`, `TimeWindow`, `DimensionsMm`, `MassGrams` — только действительно общие примитивы. `IUnitOfWork`, `IIntegrationEventPublisher`, `IIdempotencyStore`, `IOutboxWriter` — application abstractions. Infrastructure содержит `PostgresTransactionCoordinator`, `OutboxDispatcher`, `InboxDeduplicator`, `RabbitPublisher`, `RabbitConsumer`, `RedisCache`, `HealthChecks`; без бизнес-правил. Ошибки: Result для ожидаемых нарушений, исключения для непредвиденных сбоев; отмена через CancellationToken повсеместно. Не ловить Exception ради возврата 200. C# nullable enabled, warnings as errors в CI, analyzer rules; secrets не логировать.

## 5. Модули и классы

Следующие классы — обязательные концептуальные контракты, имена можно менять только согласованным PR. Не каждый value object требует отдельного проекта. Для каждой команды: DTO -> validation -> authorization -> load authoritative state -> domain method -> persist/outbox -> response. Handler и tests лежат рядом по вертикальному срезу.

### 5.1 Identity — A

- `ApplicationUser` (ASP.NET Core Identity): Id, Email, normalized email, password hash, Lockout, security stamp; `UserProfile` displayName, phone, roles, status; `DriverProfile`, `ShipperProfile`; `RefreshSession` tokenHash/familyId/expires/revoked/replacedBy; `VerificationRecord` references document IDs.
- Use cases: `RegisterUserCommand`, `LoginCommand`, `RefreshTokenCommand`, `LogoutCommand`, `VerifyEmailCommand`, `RequestPasswordResetCommand`, `ResetPasswordCommand`, `GetMeQuery`, `UpdateProfileCommand`, `VerifyDriverCommand`, `SuspendUserCommand`. `IUserDirectory.GetActorSnapshot`, `IUserAuthorizationService`; `JwtTokenService`, `RefreshTokenService`, `IdentityDbContext`, `EmailSender`.
- ASP.NET Core Identity hashes passwords, lockout; email normalized unique, refresh rotation/reuse detection; Admin creation from controlled seed/management command, no public role escalation. Profile changes audit. E-mail verification and verification decision not conflated.

### 5.2 Cargo — A

- `CargoListing : AggregateRoot<CargoId>`: ShipperId, Status, Origin/Destination `AddressSnapshot`, pickup/delivery `TimeWindow`, Items, RequiredBodyType/Capabilities, temperature range, hazmat details, loading method, service durations, `Money? OfferPrice` (nullable only in Draft; required at Publish under proposed fixed-price policy), Version, created/published/expires. Methods `CreateDraft`, `Revise`, `Publish`, `Reserve(orderId,until)`, `Assign`, `ReleaseReservation`, `Complete`, `Cancel`, `Expire`.
- `CargoItem`: Id, quantity, per-piece dimensions, mass, packaging, allowed rotations/orientations, stackable, max supported mass, fragile, hazard class, separation requirement; `CargoTotals`, `TemperatureRange`, `HazardInfo`, `LoadingAccess`, `AddressSnapshot` (human text + confirmed point + geo provider/version + zone).
- `CargoPublicationPolicy` checks mandatory data and compatibility; `CargoSpecificationValidator` cross-field validation. `ICargoRepository`, `ICargoReadService`, `ICargoReservationPort` (accepts shared transaction scope through scoped coordinator, not ambient hidden distributed transaction), `CargoDbContext`.
- `CreateCargoCommand`, `UpdateCargoCommand`, `PublishCargoCommand`, `CancelCargoCommand`, `GetCargoQuery`, `ListMyCargoQuery`, `SearchPublishedCargoQuery` (non-sensitive summary). Publish validates sender-assigned price (proposed RUB > 0) and typed geometry specification. Publish emits `CargoPublishedV1`; edits/cancel/assign/release emit versioned state events with minimal payload. Geocode result must be confirmed on map; store only permitted data.

### 5.3 Fleet — B

- `Vehicle` aggregate: DriverId, registration identity, VehicleType, BodyType, `BodyDimensions`, `DoorOpening[]` (opening location, width/height, side), `PayloadLimit`, `GrossMassLimit`, `EmptyMass`, `AxleGroup[]` (positions, tare reactions, capacities), wheelbase/geometry, external width/height/length, temperature capability/setpoint, hazard permits, loading modes, verification/status/version. `VehicleSpecSnapshot` immutable DTO for Trips/Matching.
- Methods `Create`, `UpdateSpecification`, `RequestVerification`, `Verify`, `Deactivate`; `VehicleEligibilityPolicy`, `VehicleDimensionsValidator`, `AxleSpecValidator`; `IVehicleRepository`, `IVehicleReadService`, `FleetDbContext`.
- `AddVehicleCommand`, `UpdateVehicleCommand`, `DeactivateVehicleCommand`, `SubmitVehicleVerificationCommand`, `GetVehicleQuery`, `ListDriverVehiclesQuery`, `GetVehicleSpecQuery`. Changes of spec blocked while active obligations by transactional trip check/vehicle scheduling invariant. If multi-axle mechanical model unknown -> NeedsManualReview, no automatic approval.

### 5.4 Trips — B

- `Trip` aggregate: DriverId, VehicleId, vehicle spec/version snapshot, start/end points, start time, driver-defined detour limits, cost model, `TripStop[]`, `ActiveRoutePlan`, `ActivePackingPlan`, Version, state; `TripStop` immutable identity, type (Start/Pickup/Delivery/End/Break), order/cargoId optional, point, window, service duration, estimated & actual times, status. `RoutePlan`, `RouteLeg`, `CapacityTimeline`, `PackingPlanSnapshot`, `TripCostProfile`.
- Methods `Plan`, `Activate`, `HoldCapacity(orderId,proposedPlan,expires)`, `CommitHold`, `ReleaseHold`, `CompleteStop`, `ReplanRemaining`, `Finish`, `Cancel`. Invariants: start before end, pickup precedes delivery, previous mandatory stops preserved, no negative capacity, no duplicate stop completion, no overlapping active trip for vehicle. Pending hold not replace active plan until confirmation; holds considered by candidate validation. Only Orders calls hold/commit/release.
- `TripPlanningService`, `ITripRepository`, `ITripSnapshotReader`, `ITripReservationPort`, `TripDbContext`, `TripPlanValidator`; `CreateTripCommand`, `PlanTripCommand`, `ActivateTripCommand`, `ReplanTripCommand`, `CompleteStopCommand` (for non-order stops; order stops through Orders coordinator), `FinishTripCommand`, `GetTripQuery`, `ListMyTripsQuery`. Events `TripPlannedV1`, `TripPlanChangedV1`, `TripActivatedV1`, `TripCompletedV1`.

### 5.5 Routing — B

`IRoutingProvider`, `IGeocoder`, `IAddressAutocompleteProvider`, `RouteRequest`, `RouteResult`, `TravelMatrixRequest`, `TravelMatrixResult`, `VehicleRoutingProfile`, `GeocodeCandidate`, `ProviderMetadata`, `RouteGeometry`; `GeoapifyRoutingProvider`, `GeoapifyGeocoder`, `GeoapifyAutocompleteProvider`, `GeoapifyClient`, `GeoapifyOptions`, `GeoapifyResponseMapper`, `RoutingCacheDecorator`, `RoutingResilienceHandler`, `RoutePlanner`, `RouteGeometryNormalizer`, `TruckProfileMapper`. Use cases `AutocompleteQuery`, `GeocodeQuery`, `ReverseGeocodeQuery`, `ComputeRouteQuery`, `ComputeMatrixQuery`; `RoutingDbContext` only for optional persisted audit cache if permitted. Provider external response never becomes domain type automatically. See §8 for contracts, mapping and tests.

### 5.6 Matching — B

`MatchingJob`, `Recommendation`, `CandidateCargoSnapshot`, `CandidateFilter`, `GeospatialCandidateRepository`, `CheapCapacityFilter`, `TimeWindowFilter`, `StopInsertionPlanner`, `ScheduleSimulator`, `CapacityTimelineSimulator`, `RecommendationRanker`, `ProfitEstimator`, `MatchingPipeline`, `MatchingJobHandler`, `MatchingJobConsumer`, `IMatchingReadService`, `IRecommendationReader`, `MatchingDbContext`. `StartMatchingCommand`, `GetMatchingJobQuery`, `ListRecommendationsQuery`, `CancelMatchingJobCommand`, `RevalidateRecommendationQuery` (current snapshots, no DB write outside Orders). Track stage counters/rejections/duration. Recommendation includes trip/cargo/vehicle versions, routing integration revision/dataset if exposed and packing algorithm version, validUntil, ETA confidence, route delta, packing result, scores. Status Queued/Running/Succeeded/Partial/Failed/Cancelled/Stale; partial explicitly marked if budget hit. Failed provider must not report zero matches.

### 5.7 Packing — B

`IPackingSolver`, `PackingInput`, `BoxItem`, `VehicleBody`, `Orientation`, `Placement`, `PackingStage`, `PackingResult`, `ExtremePointPackingSolver`, `PlacementValidator`, `SupportValidator`, `DoorClearanceValidator`, `UnloadAccessValidator`, `AxleLoadCalculator`, `CargoCompatibilityValidator`, `PackingPlanVerifier`, `PackingSearchBudget`. Pure deterministic library with no EF, Redis, DI requirements. Public `FeasibilityStatus` = Feasible/ProvenInfeasible/NotFoundWithinBudget/NeedsManualReview. Each placement coordinate, orientation, load/unload stop, support edges and computed axle reactions included. Independent verifier checks solver output; no `bool IsFit` with undefined uncertainty.

### 5.8 Orders — A (integration with B)

`Order` aggregate: CargoId/ShipperId/DriverId/TripId/VehicleId, CargoSnapshot, price/currency, accepted recommendation and proposed plan hash, expiration, Status, Version, timestamps, cancellation reason, evidence IDs. `OrderStatusHistory`, `OrderReservation`, `OrderLifecyclePolicy`, `OrderCoordinator`, `IOrderRepository`, `IOrderReadService`, `OrdersDbContext`; `AcceptRecommendationCommand`, `ConfirmOrderCommand`, `DeclineOrderCommand`, `MarkLoadedCommand`, `StartTransportCommand`, `MarkDeliveredCommand`, `CloseOrderCommand`, `CancelOrderCommand`, `ExpireReservationCommand`, `GetOrderQuery`, `ListMyOrdersQuery`. Every status write appends history in transaction and event. DriverFound is reservation, not guarantee. Lock/revalidate/commit protocol §11. `OrderCoordinator` synchronizes stop completion & shipment status with Trips in same transaction. Cargo/Trips ports expose only controlled operations. A owns use case; B implements trip/matching ports, shared contract approved first.

### 5.9 Tracking — B

`GpsSample`, `LatestPosition`, `TrackingSession`, `GpsBatch`, `TrackingAccessPolicy`, `GpsIngestHandler`, `PositionPublisher`, `TrackingHub`, `TripLocationReadService`, `TrackingDbContext`. `IngestGpsBatchCommand`, `GetLatestPositionQuery`, `GetTrackingHistoryQuery`; event `TripPositionUpdatedV1` or bounded live fanout (not every coordinate to global bus). GPS samples contain timestamp, coordinates, accuracy, optional speed/heading, unique client sampleId and receivedAt. Offline retry, duplicate detection, out-of-order samples do not overwrite newer live state. Shipper sees only active authorized order; revoke group subscriptions on lifecycle/authorization change. No automatic status changes from geofence alone.

### 5.10 Documents — A

`DocumentMetadata`, `UploadSession`, `DocumentType`, `ScanStatus`, `DocumentAccessPolicy`, `IObjectStorage`, `S3ObjectStorage`, `IFileScanner`, `ClamAvFileScanner` (or approved equivalent), `DocumentsDbContext`. `RequestUploadCommand`, `CompleteUploadCommand`, `ScanDocumentCommand`, `GetDownloadUrlQuery`, `VerifyDocumentCommand`, `DeleteDocumentCommand` (retention policy). Private buckets, generated keys, presigned short TTL, checksum/size/type validation, quarantine and scanner, verify server-side HEAD; never trust extension. Upload/DB not atomic -> lifecycle cleanup reconciler. Scan result clean before download/verification; scanner unavailable -> pending/quarantine. File permissions checked every request; bucket not public.

### 5.11 Notifications — A

`Notification`, `NotificationPreference`, `DeliveryAttempt`, `NotificationTemplate`, `NotificationEventConsumer`, `INotificationChannel`, `InAppChannel`, `EmailChannel`, `NotificationsDbContext`; `ListNotificationsQuery`, `MarkNotificationReadCommand`, `UpdatePreferencesCommand`. In-app mandatory, email via local test SMTP (Mailpit) and configurable production provider; retries and delivery idempotency per event/recipient/channel; external delivery exactly-once not guaranteed if provider lacks idempotency. No PII in events beyond needed stable IDs. Operationally distinguish failure from read status.

### 5.12 Reviews & Administration — A

`Review` aggregate, `RatingSummary`, `ReviewPolicy`, `CreateReviewCommand`, `ListDriverReviewsQuery`, `ModerateReviewCommand`, `ReviewsDbContext`. `DisputeCase`, `DisputeEvidence`, `AdminAction`, `AuditEntry`, `DisputeWorkflow`, `OpenDisputeCommand`, `AssignDisputeCommand`, `ResolveDisputeCommand`, `AdminSuspendUserCommand`, `AdminCancelOrderCommand`, `SearchAdminOrdersQuery`, `AdminDbContext`. Admin workflows call existing domain command contracts; no direct SQL bypass. Audit append-only, actor/action/resource/reason/time/correlationID and redacted diff. Separate support access policies and review of exceptional actions.

## 6. Хранилища и схема данных

### 6.1 PostgreSQL + PostGIS

Один кластер, база `freight`, отдельная schema и `DbContext` на модуль; `matching` использует собственную SQL проекцию доступных грузов для быстрого поиска. EF migrations per context с собственным `__EFMigrationsHistory` в схеме. Обязательные FK внутри модуля, unique/check constraints. Межмодульные ссылки — UUID с проверкой через контракт и транзакционный coordinator; для неизменяемых жизненно важных ссылок можно ADR-ом добавить FK, учитывая зависимость при выделении сервиса. Не использовать cascade delete между модулями. У каждой mutable aggregate `version bigint NOT NULL`, обновление `version+1` с optimistic concurrency token; явная обработка DbUpdateConcurrencyException. Время UTC; `created_at`, `updated_at` для mutable entities, `deleted_at` только при реальной необходимости; исторические записи immutable.

| Schema.Table | Главные столбцы (кроме id/version/timestamps по необходимости) | Индексы и ограничения |
|---|---|---|
| identity.users/roles/user_roles | Identity fields | normalized email unique, PK join |
| identity.profiles | user_id, type, status, display_name | unique user_id/type |
| identity.refresh_sessions | user_id, token_hash, family_id, expires_at, revoked_at | unique token_hash, family_id, expiry |
| cargo.listings | shipper_id, status, pickup/dropoff geography(Point,4326), windows, price, currency, totals, reserved_order_id, reserved_until, attributes | shipper_id/created_at/id; status+expiry; GiST geography; checks dates, masses, price |
| cargo.items | cargo_id, quantity, length_mm,width_mm,height_mm,mass_g,stack,rotation,hazard,packaging | FK cargo_id, positive fields |
| fleet.vehicles | driver_id, state, registration, body dimensions, external dimensions, max_payload_g, tare_g,max_gross_g, temp/hazard capabilities | driver_id/state, unique normalized registration scoped country per policy |
| fleet.doors / axle_groups | vehicle_id, geometry/limits | FK, positive dimensions/limits |
| trips.trips | driver_id,vehicle_id,vehicle_version,state, time range,route_version, cost profile | driver_id/state, exclusion vehicle_id+active time range if applicable |
| trips.stops | trip_id, plan_version, sequence, type, cargo_id, point, window, actual timestamps | unique trip_id/plan_version/sequence |
| trips.route_plans | trip_id, plan_version, geometry(LineString,4326), distance_m, duration_s, provider_version, cost | unique trip_id/plan_version, geometry index only if queries need |
| trips.packing_plans | trip_id,plan_version,algorithm_version,input_hash,verified,placements JSONB | unique trip_id/plan_version |
| trips.capacity_holds | trip_id,order_id,expires_at,proposed_plan JSONB,status | unique active hold per trip, order_id unique |
| orders.orders | cargo_id,trip_id,driver_id,shipper_id,vehicle_id,status,expires_at,snapshots JSONB, price,currency, version | partial unique active cargo_id; user/status/created_at/id; trip_id/status; expiry partial index |
| orders.status_history | order_id, from_status,to_status,actor_id,reason,occurred_at | order_id/occurred_at/id |
| matching.cargo_candidates | cargo_id, cargo_version, status, pickup/dropoff geography, windows, mass_g,volume_mm3, size/capability flags, price | GiST pickup/dropoff, status+window indexes; upsert only increasing version |
| matching.jobs | trip_id,driver_id,trip_version,status, options_hash,deadline, lease_until, progress | driver/status, expiry, partial unique active job per trip/version/options hash |
| matching.recommendations | job_id,cargo_id,versions,delta_m,delta_s,score,profit,plan_hash, snapshot JSONB, valid_until | job_id/score/id; expiry; unique job/cargo/plan_hash |
| tracking.samples | trip_id,client_sample_id,device_id,recorded_at,received_at,point,accuracy,speed | partition by recorded_at as volume grows; index trip_id/recorded_at DESC; dedup table if partitioned |
| tracking.latest_positions | trip_id, sample_id, recorded_at, point, accuracy | PK trip_id, monotonic update |
| documents.metadata | owner_id,resource_type,resource_id,object_key,size,sha256,mime,scan_status | unique object_key, resource index |
| documents.upload_sessions | document_id,expires_at,status | expiry |
| notifications.notifications | recipient_id,type, payload, read_at | recipient_id/created_at/id, unread partial index |
| notifications.delivery_attempts | notification_id,channel,event_id,state,next_retry_at | unique event_id/recipient_id/channel (recipient column required) |
| reviews.reviews | order_id,author_id,driver_id,rating,text,status | unique order_id/author_id, check 1..5 |
| admin.disputes | order_id,opened_by,status,assigned_admin_id,resolution | order_id/status |
| admin.audit_entries | actor_id,action,resource_id,reason,correlation_id,redacted_diff,occurred_at | resource/time; actor/time, retention controls |
| each producer.outbox | event_id,event_type,version,payload,occurred_at,published_at,attempts,next_attempt_at,lease_until | partial ready index, unique event_id |
| each consumer.inbox | consumer_name,event_id,processed_at | composite PK |
| orders/other writers.idempotency | actor_id,operation,key,request_hash,response/status,expires_at | unique actor/operation/key, expiry |

Use decimal/numeric for `volume_mm3` if multiplication can exceed int64; apply bounds. Add nonnegative CHECK and enums via text+check or stable smallint mapping; status values cannot be reused. Partial indexes example (actual names from migration):

```sql
CREATE EXTENSION IF NOT EXISTS postgis;
CREATE EXTENSION IF NOT EXISTS btree_gist;
CREATE INDEX ix_candidate_pickup ON matching.cargo_candidates USING gist(pickup);
CREATE INDEX ix_candidate_dropoff ON matching.cargo_candidates USING gist(dropoff);
CREATE UNIQUE INDEX ux_orders_active_cargo ON orders.orders(cargo_id)
WHERE status IN ('DriverFound','Confirmed','Loaded','InTransit','Delivered');
CREATE UNIQUE INDEX ux_active_trip_hold ON trips.capacity_holds(trip_id)
WHERE status = 'Held';
-- Time-based expiry cannot use now() in partial-index predicate; explicit status transition.
```

When order Closed, cargo remains Completed; unique active index alone insufficient, Cargo state validation mandatory. For overlapping trips use `EXCLUDE USING gist (vehicle_id WITH =, planned_range WITH &&) WHERE (state IN ('Planned','Active'))` if agreed, plus rules for overrun. Migration role separate from runtime roles. Runtime role should not CREATE/DROP; modules share one command connection for cross-schema transaction, not pretend DB ACL fully isolates modules in same process. Long queries cap timeout. EXPLAIN (ANALYZE, BUFFERS) in test data, index only justified; use keyset pagination (created_at,id), deterministic tie-breaker; no OFFSET for large lists. For route line store geography cast separately if needed; avoid WGS84 degrees as meters.

### 6.2 MongoDB

Explicitly required by original stack. Read-side only: `cargo_cards` (public summary, route area, pricing, version), `order_event_history` (projection, redacted event data), optional `driver_search_cards`. Unique `_id = cargoId`/eventId; indexes on published status/date, owner where needed, event aggregateId/version. Apply only increasing source version for snapshots; per-aggregate ordered history by version, not arrival. PostgreSQL events/outbox and audit history authoritative. Preserve retained event archive or rebuild from PostgreSQL snapshots + status/history tables; deleting dispatched outbox without source rebuild would break projection recovery. Backfill with version-aware upsert, checkpoint, compare counts/versions; alert on lag. Mongo failure degrades list reads to authoritative limited query or returns 503; booking does not depend on Mongo. No dual write in HTTP transaction. No personal contact data in public projection.

### 6.3 Redis

Cache-aside, never sole authority for capacity/reservation/idempotency. Keys: `freight:{env}:route:{provider}:{revision}:{datasetOrUnknown}:{profileHash}:{optionsHash}:{waypointsHash}` TTL proposed 10–60 min for static model; `matrix:*`; `match:{jobId}:page:*` TTL 15 min; `geocode:*` only if licensing allows; `rate:{actor}:{bucket}`; `tracking:latest:{tripId}` TTL 60 s; SignalR backplane optional with multiple API replicas. Add jitter to TTL, bounded sizes, metrics hit/miss, single-flight. For locks: `SET key token NX PX ttl` + compare-token release via Lua, use only for stampede/work dedup, not business invariant; lock expiry can permit parallel work, DB is authority. Refresh sessions persisted PostgreSQL; Redis only session lookup acceleration. Separate volatile cache from durable Redis functions if using backplane/rate limit. On Redis unavailable cache miss fallback with throttling, no authorization bypass. Dataset version in route cache key; invalidate on plan/cargo versions.

### 6.4 Object storage

S3 adapter via AWSSDK.S3; private buckets `documents-quarantine`, `documents-clean` (or prefixes with policies), versioning and encryption where supported, lifecycle policies. MinIO community source-only AGPL distribution is a deployment/licensing decision; do not assume `minio/minio:latest` is a maintained image. Consider self-hosted S3-compatible alternative after license/security review; local fixture for tests. Object key random, no original filename in public URL. Verify checksum and size; copy from quarantine after scan, idempotent finalization and reconciler. DB contains metadata only. Backups encrypted + restore drills.

## 7. Контракты HTTP и событий

### 7.1 Общие правила HTTP

REST JSON `/api/v1`; OpenAPI — проверяемый контракт, генерировать TS types/client из committed спецификации; breaking change запрещен в v1. UTC ISO 8601, enums строками, JSON camelCase, явно задокументированные единицы. `Authorization: Bearer <access-token>`; refresh cookie HttpOnly Secure SameSite и CSRF-защита (см. §14). `Idempotency-Key` для создания/резерва/смены статуса/запуска job; `If-Match` (ETag из version) для конкурентных изменений; 412 для несовпадения If-Match, 409 для business conflict. Ошибки RFC 9457 Problem Details с `code`, `traceId`, `errors` для валидации. 400 malformed; 401 missing/expired authentication; 403 forbidden (404 при сокрытии чужого resource); 404 not found; 409 state conflict; 422 valid shape but unprocessable business input; 429 rate limit + Retry-After; 503 provider outage. 201 Location для созданных ресурсов; 202 Location для jobs; 204 без тела. Cursor opaque base64url с HMAC или серверный cursor; pageSize 1–100 (предлагается), сортировка стабильная; фильтры allowlist. Не отдавать stacktrace, SQL, tokens, private contact. Rate limit раздельно login, geocode, matching, GPS.

| Method & path | Владелец | Actor / контракт |
|---|---|---|
| POST /auth/register, /auth/login, /auth/refresh, /auth/logout | A | public/refresh session; register: email,password,requestedBusinessRoles |
| POST /auth/verify-email, /auth/password-reset/request, /auth/password-reset/confirm | A | одноразовые токены, ответ без enumeration |
| GET /users/me; PATCH /users/me | A | current actor |
| POST /cargo; GET /cargo/mine; GET /cargo/{id} | A | shipper; detail access-controlled |
| PATCH /cargo/{id}; POST /cargo/{id}/publish; POST /cargo/{id}/cancel | A | owner, version/state |
| GET /cargo/published | A | verified driver; public-safe projection, cursor |
| POST /vehicles; GET /vehicles/mine; GET /vehicles/{id}; PATCH /vehicles/{id} | B | driver owner |
| POST /vehicles/{id}/verification; POST /vehicles/{id}/deactivate | B | driver owner |
| GET /geo/suggestions?q=...; GET /geo/search?q=...; GET /geo/reverse?latitude=...&longitude=... | B | authorized; autocomplete, full address, reverse separately; validate country/coordinates, bounded results; provider quota outside domain |
| POST /trips; GET /trips/mine; GET /trips/{id} | B | driver owner |
| POST /trips/{id}/plan; /activate; /replan; /finish; /cancel | B | driver owner, version; plan preserves obligations |
| POST /trips/{id}/matching-jobs | B | driver owner; 202 jobId |
| GET /matching-jobs/{id}; GET /matching-jobs/{id}/recommendations | B | driver owner; status/progress/cursor |
| POST /matching-jobs/{id}/cancel | B | driver owner |
| POST /orders | A | driver; `{recommendationId}` + idempotency key; 201 reserved |
| GET /orders/mine; GET /orders/{id}; GET /orders/{id}/history | A | participating actor or admin |
| POST /orders/{id}/confirm; /decline; /cancel; /loaded; /in-transit; /delivered; /close | A | per §2; version; evidenceIds/reason where required |
| POST /trips/{id}/gps/batches | B | assigned driver/authorized device; dedup sample IDs |
| GET /orders/{id}/tracking/latest; /tracking/history | B | order participant, retention and access scope; cursor |
| /hubs/tracking | B | SignalR, authorized subscription by order id, revocation |
| POST /documents/uploads; POST /documents/{id}/complete; GET /documents/{id}/download-url | A | resource access policy |
| GET /notifications; POST /notifications/{id}/read | A | owner |
| POST /orders/{id}/review; GET /drivers/{id}/reviews | A | closed order, shipper; sanitized public reviews |
| POST /orders/{id}/disputes; GET /disputes/{id} | A | parties / assigned admin |
| GET /admin/users; /orders; /disputes; POST /admin/users/{id}/suspend | A | policy-specific admin |
| POST /admin/documents/{id}/verify; /admin/disputes/{id}/resolve | A | audited admin, reason/version |

Paths in table use prefix `/api/v1`. Each grouped path is separate endpoint; no generic `PATCH status` bypass. Stop completion for order stops occurs through order commands with `stopId`, actual event time and evidence; non-order stop completion via `POST /trips/{id}/stops/{stopId}/complete`. Verification of driver is `POST /admin/drivers/{id}/verify`; vehicle `POST /admin/vehicles/{id}/verify`. Admin cancellation, review moderation and disputes assignment have explicit commands and endpoints `POST /admin/orders/{id}/cancel`, `/admin/reviews/{id}/moderate`, `/admin/disputes/{id}/assign`. Define OpenAPI examples, auth schemes, status codes, schema constraints per endpoint before merge. UI never calculates authoritative ETA/profit/eligibility.

### 7.2 DTO example: cargo creation

```json
{
  "pickup": {"addressText":"Склад A", "latitude":55.75,"longitude":37.62,"timeZone":"Europe/Moscow"},
  "delivery": {"addressText":"Склад B", "latitude":56.85,"longitude":35.91,"timeZone":"Europe/Moscow"},
  "pickupWindow":{"start":"2026-12-10T07:00:00Z","end":"2026-12-10T09:00:00Z"},
  "deliveryWindow":{"start":"2026-12-10T11:00:00Z","end":"2026-12-10T15:00:00Z"},
  "pickupServiceSeconds":1800,"deliveryServiceSeconds":1800,
  "items":[{"quantity":4,"lengthMm":1200,"widthMm":800,"heightMm":900,"massGrams":250000,"packaging":"Pallet","allowedOrientations":["XYZ","YXZ"],"stackable":false,"maxSupportedMassGrams":0,"fragile":false,"hazardClass":null}],
  "temperatureRangeCelsius":null,"requiredLoadingMode":"Rear","offerPrice":{"amount":"18000.00","currency":"RUB"}
}
```

Totals computed by server; actual private address visible to owner and authorized order participant; before reservation return coarse area and enough route metrics without full private address/contact. Coordinates are illustrative; Russia is the confirmed market; RUB-only is proposed pending confirmation. Response `id`, `version`, `status`, `totals`, `createdAt`.

### 7.3 DTO example: recommendation

```json
{
  "id":"<uuid>","jobId":"<uuid>","cargoId":"<uuid>","tripId":"<uuid>",
  "versions":{"cargo":7,"trip":12,"vehicle":3,"routingIntegrationRevision":"v1","routeDataset":null,"packing":"ep-1.0"},
  "validUntil":"2026-12-10T07:10:00Z",
  "baseDistanceMeters":420000,"proposedDistanceMeters":445000,"additionalDistanceMeters":25000,
  "additionalDrivingSeconds":2100,"additionalTotalSeconds":5700,
  "minRemainingPayloadGrams":1200000,"minRemainingVolumeMm3":"2800000000",
  "estimatedIncrementalProfit":{"amount":"13500.00","currency":"RUB","confidence":"Estimated"},
  "packingStatus":"Feasible","score":0.78,"planHash":"<sha256>",
  "stops":[{"type":"Pickup","stopId":"<uuid>","arrivalAt":"2026-12-10T07:45:00Z","departureAt":"2026-12-10T08:15:00Z"}],
  "warnings":["NoLiveTraffic"]
}
```

Real response includes entire ordered stop list (example shortened), summary and route GeoJSON via detail endpoint/field, per-leg capacity, packing stages/diagram input, duration includes waiting/service; min residual payload and volume do not imply contiguous fit. Negative deltas possible if replanning improves route; clearly label. Recommendation must never claim legality or arrival guarantee. Stale result -> refresh, do not silently accept different economics/stops. `GET /matching-jobs/{jobId}/recommendations/{id}` returns complete plan for owner.

### 7.4 Межмодульные контракты (согласовать до параллельной работы)

```csharp
// Freight.Routing.Contracts — conceptual signatures, implementation in B
public interface IRoutingProvider
{
    Task<RouteResult> RouteAsync(RouteRequest request, CancellationToken ct);
    Task<TravelMatrixResult> MatrixAsync(TravelMatrixRequest request, CancellationToken ct);
}
public interface IGeocoder
{
    Task<IReadOnlyList<GeocodeCandidate>> SearchAsync(GeocodeRequest request, CancellationToken ct);
    Task<GeocodeCandidate?> ReverseAsync(GeoPoint point, CancellationToken ct);
}
public interface IAddressAutocompleteProvider
{
    Task<IReadOnlyList<GeocodeCandidate>> SuggestAsync(GeocodeRequest request, CancellationToken ct);
}
// Freight.Matching.Contracts
public interface IRecommendationReader
{
    Task<RecommendationSnapshot?> GetAsync(Guid recommendationId, Guid driverId, CancellationToken ct);
}
// Freight.Trips.Contracts — within command transaction
public interface ITripReservationPort
{
    Task<TripReservationSnapshot> LockAndReadAsync(Guid tripId, CancellationToken ct);
    Task HoldAsync(TripHoldRequest request, CancellationToken ct);
    Task CommitAsync(Guid tripId, Guid orderId, CancellationToken ct);
    Task ReleaseAsync(Guid tripId, Guid orderId, CancellationToken ct);
}
// Freight.Cargo.Contracts — analogous atomic LockAndRead/Reserve/Assign/Release/Complete
public interface ICargoReservationPort
{
    Task<CargoReservationSnapshot> LockAndReadAsync(Guid cargoId, CancellationToken ct);
    Task ReserveAsync(CargoReserveRequest request, CancellationToken ct);
    Task AssignAsync(Guid cargoId, Guid orderId, CancellationToken ct);
    Task ReleaseAsync(Guid cargoId, Guid orderId, CancellationToken ct);
}
```

DTO `TripHoldRequest` includes trip/version, orderId, vehicleVersion, proposed immutable stops/route/packing plans, validUntil, planHash; `CargoReserveRequest` includes cargoId/version, orderId, expiration. Hold/commit/release use same scoped DB connection/transaction, don't call network or start own transaction; check orderId/ownership and state. `IVehicleReadService` returns immutable capability snapshot. `ICargoReadService` for authoritative versions/batch snapshots. B provides `IRecommendationRevalidator` computing against supplied snapshots outside lock and returning exact snapshot versions; A verifies those under lock. A provides `IOrderReadService` checking order participants and stage for B's tracking. Fake implementations for each developer's isolated integration tests; contract tests exercise real adapters. `ITripOrderLifecyclePort` for load/unload/stop completion and capacity timeline. Define signatures, DTO field meanings, nullability, error codes, transaction requirement, versioning in `docs/api/module-contracts.md`. Code above is blueprint, not compiled implementation.

### 7.5 Events / RabbitMQ

Exchange durable `freight.events.v1` (topic); `freight.commands.v1` for work requests; distinct durable queues per consumer (e.g. `matching.cargo-projection.v1`, `matching.compute.v1`, `routing.recalculate.v1`, `notifications.order.v1`, `mongo.cargo-projection.v1`, `mongo.order-history.v1`, `documents.scan.v1`). Bind routing key `cargo.published.v1` etc. Queue per service consumer group; different consumers each receive their own copy. No single common queue for unrelated subscriber types. Use persistent messages, publisher confirms and mandatory routing/unroutable handling, bounded prefetch and manual ack after DB commit. In production quorum queues if multi-node deployment meets quorum needs; single-node dev is not HA. Retry exponential bounded with jitter, delayed retry queues/TTL-DLX with explicit routing, DLQ with replay operator and reasons; poison messages never infinite requeue. Queue declaration versioned/configured, no incompatible redeclare.

```json
{"eventId":"<uuid>","type":"order.confirmed.v1","schemaVersion":1,"aggregateId":"<uuid>","aggregateVersion":3,"occurredAt":"2026-12-10T07:00:00Z","correlationId":"<uuid>","causationId":"<uuid>","payload":{"orderId":"<uuid>","cargoId":"<uuid>","tripId":"<uuid>"}}
```

Events: CargoPublished/Revised/Reserved/Released/Assigned/Cancelled/Completed/Expired; TripPlanned/PlanChanged/Activated/Completed; OrderDriverFound/Confirmed/Loaded/InTransit/Delivered/Closed/Cancelled; DocumentScanCompleted/Verified; UserSuspended; ReviewModerated. Commands: `matching.compute.v1(jobId)`, `routing.recalculate.v1(tripId,expectedVersion)` (never overwrites confirmed obligations), `documents.scan.v1(documentId)`, notifications delivery (attemptId). Outbox row created with business transaction. Consumer inbox uniqueness and side effects in same transaction where possible; external calls need their own idempotency/reconciliation. Mongo projections use idempotent update by version (not mark PostgreSQL inbox first without writing Mongo); ordering across messages not guaranteed. Contract JSON schemas and fixtures in docs/events, consumers ignore additive fields; breaking change -> new version/exchange routing. Trace context W3C propagated in headers; no large route geometry or files on broker, send references. §11 reliability protocol.

## 8. Карты и маршрутизация

### 8.1 ADR-002: Geoapify как внешний поставщик; проверенные функции

Выбран Geoapify: не нужно разворачивать Valhalla, Nominatim, Photon/Pelias, tile server, импортировать PBF, скачивать всю Россию или обслуживать собственные графы. Архитектурный порт остается независимым от поставщика. React Leaflet отображает raster tiles и собственные GeoJSON-слои, PostGIS хранит и фильтрует координаты, C# выполняет подбор/упаковку. GIS не принимает бизнес-решения и не бронирует грузы. Браузер получает только тайлы напрямую; маршруты, матрицы и геокодирование через .NET API.

| Функция | Endpoint | Кто вызывает |
|---|---|---|
| Address Autocomplete | GET `https://api.geoapify.com/v1/geocode/autocomplete` | Backend при вводе адреса |
| Geocoding | GET `https://api.geoapify.com/v1/geocode/search` | Backend при полном адресе, если не выбрана подсказка |
| Reverse Geocoding | GET `https://api.geoapify.com/v1/geocode/reverse` | Backend при выборе точки на карте |
| Routing | GET `https://api.geoapify.com/v1/routing` | Routing/Trips/Matching |
| Route Matrix | POST `https://api.geoapify.com/v1/routematrix` | Matching через Routing contract |
| Map Tiles | GET `https://maps.geoapify.com/v1/tile/osm-bright/{z}/{x}/{y}.png` | React Leaflet, отдельный публичный ограниченный ключ |
| GPS | `navigator.geolocation.watchPosition` (предложение, GPS OPEN) | Driver UI; передача в наш Backend/SignalR, без GIS-вызова на каждую координату |

### 8.2 Фактические результаты исследования 06.12.2026

Источник: сообщения команды, JSON из Playground и PowerShell, скриншоты личного кабинета. Smoke выполнен пользователем, не симуляция. Оригинальные длинные ответы хранить как очищенные fixtures или короткие извлечения; не коммитить ключи. Статистика кабинета на момент проверки оставалась 0, поэтому фактическое списание и время обновления статистики не подтверждены. Ключ, ранее раскрытый в переписке, отозвать/заменить; не переносить в документ, код или GitHub.

| Проверка | Результат | Вывод |
|---|---|---|
| Тариф | Free, 0 USD, 3000 credits/day, до 5 req/s | Достаточность для демо оценочная; это фактический лимит, не предположение о масштабе продукта |
| Autocomplete | Playground: подсказки работают; собственный ключ: запрос `Казань, Баум` вернул два варианта Azimut отеля | Не гарантирует подсказку нужной улицы; точный ввод и выбор pin обязательны как fallback |
| Geocoding | Казань, Баумана, 1 → lat 55.7954364, lon 49.1075254, building, confidence 1, full_match | Точный адрес на примере найден; все поля не считать обязательными |
| Reverse | Та же точка → тот же дом, но `county=Устюженский район`, `state_code=TT`, иной place_id | Не доверять административным данным слепо; сохранять подтвержденную точку и адрес, внутренний UUID |
| Routing `truck` | Москва → Казань: 822240 м, 43130.351 сек через собственный ключ, toll=true | Геометрия MultiLineString, время в секундах, расстояние в метрах; движение без загрузки/отдыха |
| Routing stopover | Москва → Владимир → Чебоксары → Казань: 842311 м, 44313.471 сек, три legs (186877, 485489, 169944 м; сумма отличается от total на 1 м вследствие точности представления, не требовать битового равенства) | +20071 м, ~1183 сек движения к базовому маршруту; реальный ETA больше из-за операций |
| Длинный маршрут | Москва → Владивосток построен в Playground; линия визуально затрагивает другие страны | Дальность подтверждена, внутрироссийский маршрут не доказан; проверка границ обязательна для режима без транзита |
| Matrix 4×4 | Playground: 16 направленных ячеек; Москва→Владимир 188760 м, обратно 185600 м | Матрица асимметрична |
| Matrix 2×2 | Свой ключ: 675657, 828035 / 485489, 636564 м | POST доступен; отдельные оценки могут различаться между запросами и Routing |
| Map Tiles | Казань до зданий в Playground; свой ключ: HTTP 200, image/png | Растровая карта `osm-bright` доступна; готовый пример Leaflet получен |

Это проверка доступности всех шести endpoint, а не исчерпывающий тест качества по РФ, производительности, индивидуальных параметров грузовика, юридической допустимости или будущей доступности сервиса. В ADR зафиксировать выбранный стек, ошибки данных и сценарии регрессии. Остальные профили (light/medium/heavy/long/hazmat) подтверждать отдельными smoke/contract cases, не считать проверенными только потому, что `truck` работает.

### 8.3 HTTP contracts, DTO и нормализация

Все query strings формировать с URL encoding и invariant culture. Ключ добавляется только внутри client; никогда не логировать URL с apiKey. Autocomplete: `text`, `lang=ru`, `limit=5`, `filter=countrycode:ru`, `format=json`. Geocode: `text`, `lang=ru`, `filter=countrycode:ru`, `format=json`. Reverse: именованные `lat`/`lon`, `lang=ru`, `format=json`. Для reverse проверять страну возвращаемого места и координат самостоятельно. Тип результата/уверенность не заменяют подтверждение пользователем. Можно выбрать точный результат autocomplete без повторного geocoding. При пустых/неоднозначных результатах — поиск полного адреса, затем pin с ручным подтверждением. Не заменять точку въезда на склад центроидом здания; сохранить отдельно адрес и подтвержденную loading access point. POI и улицы не одно и то же. Debounce 350 ms (стартовый параметр), минимум 3 символа, отмена предыдущего запроса и защита от устаревшего ответа. Дедупликация по нормализованному адресу и близким координатам только для UI, не по одному place_id.

```csharp
// Freight.Routing.Infrastructure/Providers/Geoapify/Models — illustrative external DTOs
public sealed record GeoapifyGeocodeResponse(
    [property: JsonPropertyName("results")] IReadOnlyList<GeoapifyAddressDto> Results);
public sealed record GeoapifyAddressDto(
    [property: JsonPropertyName("formatted")] string? Formatted,
    [property: JsonPropertyName("lat")] double? Latitude,
    [property: JsonPropertyName("lon")] double? Longitude,
    [property: JsonPropertyName("country_code")] string? CountryCode,
    [property: JsonPropertyName("city")] string? City,
    [property: JsonPropertyName("state")] string? State,
    [property: JsonPropertyName("street")] string? Street,
    [property: JsonPropertyName("housenumber")] string? HouseNumber,
    [property: JsonPropertyName("result_type")] string? ResultType,
    [property: JsonPropertyName("place_id")] string? PlaceId,
    [property: JsonPropertyName("timezone")] GeoapifyTimezoneDto? Timezone,
    [property: JsonPropertyName("rank")] GeoapifyRankDto? Rank);
public sealed record GeoapifyTimezoneDto([property: JsonPropertyName("name")] string? Name);
public sealed record GeoapifyRankDto(
    [property: JsonPropertyName("confidence")] double? Confidence,
    [property: JsonPropertyName("match_type")] string? MatchType);
```

Normalize to provider-neutral `GeocodeCandidate(GeoPoint, DisplayAddress, CountryCode, City?, Region?, Street?, HouseNumber?, ResultType?, Confidence?, TimeZoneId?, ProviderPlaceId?, SourceMetadata)`; coordinates finite in [-90,90]/[-180,180], no empty/missing -> zero conversion, timezone validate IANA ID, if missing require confirmation. PostgreSQL uses UTC for instants; local time windows resolved with confirmed timezone. `bbox` optional, can center viewport, not a physical loading polygon. Store user confirmation, source and timestamps; do not make provider place ID PK or unique global address key. Metadata/license preservation required.

Routing request `waypoints=55.750541,37.617478|55.794648,49.111502`, `mode=truck`, `units=metric`, `lang=ru`, `type=balanced`, `traffic=free_flow`, `intermediate_waypoint_mode=stopover`, `optimize_stops=false`. URL-encode pipe; the waypoint string is **lat,lon**, unlike GeoJSON. Same options/profile for comparable candidates. Fixed start/end, no provider reordering: our constraints define order. Paid roads allowed by default (proposal); no actual toll amount implied by `toll`. Optional `admin_areas` / route details use documented options; ensure actual country evidence before marking a route domestic. If country info incomplete/unknown, flag and block auto-accept in domestic-only mode. Avoid specified countries where supported, then verify result; policy on foreign transit OPEN. Truck profile mapping uses gross vehicle mass/height and capability metadata, not payload alone; use conservative supported mode, return UnsupportedProfile or NeedsReview if actual dimensions/hazmat not modeled. No automatic car fallback. Provider route is a planning estimate, not legal clearance.

`GeoapifyRouteResponseDto.Features[]` → `GeoapifyRouteFeatureDto.Properties` + `Geometry`; properties contain `mode`, `distance`, `distance_units`, `time`, `waypoints`, `legs`, `toll?`; legs contain `distance`, `time`, optional `steps`; geometry `type=MultiLineString` and `double[][][] Coordinates` (each position `[longitude,latitude]`). Required fields nullable in wire DTO then explicitly validated; missing/empty feature, null distance or invalid geometry -> typed failure; require `legs.Count == stops.Count - 1` for stopover, nonnegative finite values, unit check, reasonable point/leg correspondence, no assume exact snap equality. Steps indexes local to leg; no need to persist turn-by-turn instructions for matching. Preserve ordered legs and full geometry in NTS `MultiLineString`, SRID 4326, PostgreSQL geography mapping; round time up only at agreed schedule boundary, keep original seconds precision. `RouteResult` includes legs/geometry/total meters+seconds/snapped points/toll status/profile/normalized request hash/retrievedAt/provider info/quality warnings. Provider dataset/version may not be exposed; use nullable `ProviderDatasetVersion`, actual configured integration revision, fetchedAt and plan snapshot version; do not invent version or assume stable results across calls. No fake live traffic.

Matrix POST body example (coordinates `[lon,lat]`):

```json
{"mode":"truck","units":"metric","traffic":"free_flow","sources":[{"location":[37.617478,55.750541]},{"location":[40.40752,56.128889]}],"targets":[{"location":[47.248099,56.139959]},{"location":[49.111502,55.794648]}]}
```

DTO `GeoapifyMatrixResponseDto(Sources, Targets, SourcesToTargets, Units, DistanceUnits, Mode)`; `GeoapifyMatrixPointDto(OriginalLocation, Location)`; cell `GeoapifyMatrixCellDto(SourceIndex, TargetIndex, Distance?, Time?, Status?)`; map snake_case via JsonPropertyName or explicit serializer naming policy. Response normalized to directed matrix keyed by stable input point IDs/indices. Check bounds, counts, duplicates, missing and unreachable cells; zero allowed for same location, never use as default for missing values. Use same mode/options, but Matrix estimates and final Routing may disagree; do not assert identical distance. Final routing and final schedule determine acceptance. Use tolerance for rounding only, not for ignoring changed obligations. Build batches respecting actual documented max points/cells/request size, bounded parallelism and cancellation. External matrix is not a packing solver.

### 8.4 Реализация адаптера, кэш, отказоустойчивость

```text
src/Modules/Routing/Freight.Routing.Infrastructure/
  Providers/Geoapify/
    GeoapifyOptions.cs
    GeoapifyClient.cs
    GeoapifyGeocoder.cs
    GeoapifyAutocompleteProvider.cs
    GeoapifyRoutingProvider.cs
    GeoapifyResponseMapper.cs
    Models/GeoapifyGeocodeResponse.cs
    Models/GeoapifyRouteResponse.cs
    Models/GeoapifyMatrixResponse.cs
  Caching/RoutingCacheDecorator.cs
  Resilience/ProviderRateLimiter.cs
  DependencyInjection.cs
```

Typed `HttpClient` via IHttpClientFactory, `Microsoft.Extensions.Http.Resilience`; options validated startup, fixed allowed HTTPS base URL `https://api.geoapify.com/`, no user-controlled endpoint. Explicit HTTP timeout and overall deadline, bounded connection pool/concurrency, retry transient network/408/429/5xx only within budget, honor Retry-After, jitter, circuit breaker, no retry 400/401/403 or definitive unreachable. Matrix POST is read-only computation; retry only because no business mutation, still counts quota. 401/403 configuration fault, 429 provider capacity/quota, 5xx transient, no route domain outcome distinct from outage. Sanitize all error bodies, traces and automatic HTTP logs (API key in query); return typed error/ProblemDetails, never expose provider URL with key. Limit JSON bytes/depth/coordinate counts, async streaming where helpful, cancellation propagated. No remote call under booking DB locks.

Redis cache-aside for normalized geocode/route/matrix; key includes provider, integration revision, available dataset version or unknown marker, ordered coordinates, profile, options/traffic/departure bucket as applicable, request type. No aggressive rounding near route/road/door/access constraints; use canonical serialization. Exact confirmed address/route snapshots persist in PostgreSQL, not only cache. Suggested TTL static route/matrix 10–60 min, geocode 1–7 days (tune freshness, licensing); failures not cached as no results; short negative cache only definitive no-match if allowed. Single-flight keyed by normalized request, TTL jitter, bounded cache memory and size. Redis failure falls back to bounded provider calls or explicit degraded result, not unbounded stampede. Metric requests, duration, retries, status, cache hit, matrix cells, estimate credits, circuit state, response bytes. No PII or secrets in metrics/logs. External terms allow data reuse subject to license/attribution, review terms and source before redistribution. Show Geoapify, OpenMapTiles, OpenStreetMap contributors attribution on map; retain source metadata for geocoding. No prefetch of tiles in bulk.

### 8.5 Quota is an infrastructure policy, not a product invariant

**User decision:** when designing performance, assume sufficient GIS provider capacity. No hardcoded 3000/day or 5 RPS in domain, scoring, candidate cutoff or business eligibility. These are actual Free-plan limits in Demo only; ScaleTest uses controllable provider emulator, separate concurrency configuration and no real network calls. Do not send stress tests to Geoapify, disable real quota guards, or bypass quota using multiple accounts/keys. For real future scale, purchase sufficient quota or replace provider behind ports and rerun contract tests. Protect even unlimited upstream from timeouts, cascading failures, queue growth and repeated work. Request rate and credit consumption differ. As of documentation reviewed 06.12.2026, routing baseline 1 credit per leg plus distance/extra options; matrix baseline max(S,T) × min(S,T,10) plus additional distance/avoidance costs; tile 0.25 credits. This is sizing information, not exact observed billing. Config `Geoapify:RequestsPerSecond`, `DailyCreditBudget`, `MaxConcurrency` applied to real HTTP only; track locally across API/Worker replicas (Redis or centralized budget), leave headroom for direct browser tile requests, actual provider limits prevail. Set quota exhaustion to `ProviderQuotaExceeded`/partial result with explicit status; no fake coordinates or empty success. Review actual dashboard after it updates; daily credits are not automatically transferable across days.

### 8.6 Frontend integration and reproducible test deliverables

Install `leaflet`, `react-leaflet`, `@types/leaflet` (pin compatible versions); CSS `leaflet/dist/leaflet.css`; Next.js client-only map via `next/dynamic` with `ssr:false` in a Client Component. Container explicit height, no browser global on SSR; React Leaflet MapContainer, TileLayer, GeoJSON, Marker, useMap fitBounds and invalidateSize; clean up listeners. Use `GeoJSON` for `[lon,lat]` directly, Leaflet Marker/Polyline arrays `[lat,lon]`. Map style osm-bright; separate client tile-only key where restrictions supported, restrict origin/referrer per provider, never expose server credential in `NEXT_PUBLIC_*`. Client key inherently public; separate backend key, protect endpoint with auth/rate limits. Map error state and attribution remain visible. Show base route and proposed route different line styles, labeled stops, cargo markers, route warnings, latest GPS freshness. No routing from UI directly; avoid drawing arbitrary straight lines as valid routes. GeoJSON for visualization may be simplified at display zoom without changing authoritative geometry used by matching; large response budget and cache. No GIS Docker services.

B00 smoke evidence in `docs/geo/verification.md`; sanitized JSON fixtures under `tests/Fixtures/Geoapify/`: geocode, reverse with inconsistent region, autocomplete POI, 2/4-stop routing, matrix asymmetric, missing cell/error, large geometry. B02 implements typed adapter and tests 401/429/5xx, timeout/cancel, invalid JSON, changed field, swapped coordinates, unreachable, profile unknown, stale recommendation. Real smoke opt-in locally using env key; CI offline with HTTP mock/replay, no secrets. Live browser test verifies tile loading, markers and route; no external stress. Remaining checks: real country/admin area result for long route, actual quota stats, representative other truck profiles and coverage, not blockers to writing adapters; unresolved route cases cannot be marked automatically feasible. See §15 for separate load test.
## 9. Алгоритм подбора

### 9.1 ADR-003: дешевые ограничения до дорогих вычислений

Не выбирать между «сначала вместимость» и «сначала расстояние» как двумя монолитными этапами. Вес, объем, тип кузова, температурный режим и максимальный размер места — дешевые SQL/CPU проверки; corridor через GiST PostGIS — тоже дешевый индексированный фильтр. Выполнять их в одной selection stage, а фактический порядок определяет query planner. Геометрия маршрута ≠ расстояние по дорогам. Временное окно проверяется сначала оптимистической нижней оценкой, затем точным schedule simulation. Дорогие этапы — вызовы дорожного движка (matrix/route), комбинаторика остановок и 3D packing. 3D packing не запускать на всем каталоге. Базовые проверки capacity не заменяют реальную укладку. Все thresholds являются стартовыми параметрами профилирования, не универсальными константами.

```mermaid
flowchart TD
  A[Snapshot trip, vehicle, committed orders] --> B[Indexed corridor + windows + static compatibility]
  B --> C[Cheap capacity bounds / time lower bounds]
  C --> D[Road matrix + feasible insertion pairs]
  D --> E[Per-leg load timeline and exact time simulation]
  E --> F[3D packing + independent verifier per plan]
  F --> G[Exact route + final schedule and packing validity]
  G --> H[Rank + save versioned recommendations]
  H --> I[On accept: authoritative revalidation + atomic reserve]
```

### 9.2 Stage 0 — вход и базовый план

Driver selects owned trip, configured detour distance/time, min profit optional, departure and current completed stops. Snapshot immutable `TripVersion`, `VehicleVersion`, route+mandatory stops, onboard boxes and confirmed/held commitments, costs, departure, time windows, provider integration revision and dataset if exposed. Validate no stale/unverified vehicle or invalid baseline. If trip active, anchor to current confirmed location/onboard state (GPS stale -> require manual location confirmation); preserve completed prefix and frozen stops; do not assume entire original route is ahead. If existing route infeasible, return `TripNeedsReplan` rather than generate invalid recommendations. Baseline distance/time/cost measured by same routing provider/profile as candidate. Matching job persists snapshot/options hash and deadlines; repeated requests same job key reuse unless force refresh and policy permits. 202 job, cancel cooperative.

### 9.3 Stage 1 — индексированный отбор кандидатов

Source `matching.cargo_candidates` SQL projection, contains version and only published eligible rows. Projection lag measured; authoritative current state at reservation. Corridor follows remaining route polyline, not straight start-end. Both pickup and delivery near corridor according to product policy; if only pickup near route allowed, change filter and detour rules by ADR. Use `geography` meter units; test date line/cross-region. Example query (not copy-paste final schema; column types must match migrations):

```sql
SELECT c.cargo_id, c.cargo_version, c.pickup, c.dropoff,
       c.mass_g, c.volume_mm3, c.pickup_window_start, c.delivery_window_end
FROM matching.cargo_candidates c
WHERE c.status = 'Published'
  AND c.expires_at > @now
  AND c.mass_g <= @vehiclePayloadG
  AND c.volume_mm3 <= @bodyVolumeMm3
  AND c.pickup_window_end >= @earliestDeparture
  AND c.delivery_window_start <= @latestTripEnd
  AND ST_DWithin(c.pickup, @remainingRoute::geography, @corridorMeters)
  AND ST_DWithin(c.dropoff, @remainingRoute::geography, @corridorMeters)
  AND (c.required_capabilities & @vehicleCapabilities) = c.required_capabilities
ORDER BY c.pickup_window_end, c.cargo_id
LIMIT @batchSize;
```

Use Npgsql parameterized geometry/geography and Dapper or EF spatial query; no string-built SQL. Typical starting corridor 25 km, batchSize 200, total candidate budget 1000, configurable driver limits. These are product heuristic boundaries; do not claim exhaustive global optimum. Paginate candidates using stable keyset rather than silently ignoring all beyond LIMIT; if job budget exhausted mark Partial with counts. `ST_DWithin` supports spatial index. Avoid `ST_Distance` on entire table; after prefilter calculate proximity score and projection along line; line fraction is heuristic only (loops, road direction, crossing). Do not use planar degree distances as meters. Verify query plan under realistic selectivity; Postgres can combine B-tree/GiST/bitmap scan, not impose WHERE evaluation order. With long trips split into sections only if benchmarks justify and dedup cargo IDs. 

Static checks: individual box rotations must fit within body bounds (and door dimensions if fixed loading mode); cargo mass/volume <= absolute vehicle limits, capability compatibility, permits, cold-chain, loading type, mutually exclusive temperature range, available operating time. Do NOT compare candidate weight against global minimum residual on entire trip before knowing insertion interval: cargo may occupy only an empty section. Use absolute upper bounds early; actual free capacity per leg later. Hazard classes incompatible with current load only when overlap known (can early-reject absolute prohibited classes). Lower bound time from conservative distance/max plausible speed can reject definitely impossible windows; do not reject uncertain ETA; early straight-line distances not exact route.

### 9.4 Stage 2 — матрица и вставка остановок

For current ordered stops S0..S(n-1), enumerate insertion gaps i,j where pickup before delivery, start/end fixed, completed/frozen prefix preserved. Existing stop relative order unchanged in first solver; for each candidate O(n²) pairs. For n=12, about 78 ordered gap pairs including same gap depending indexing. If both added in same gap, cost `d(A,P)+d(P,D)+d(D,B)-d(A,B)`; separate gaps delta sum local edge substitutions. Matrix directed asymmetric, do not assume d(A,B)=d(B,A). Precompute matrix for candidate pickup/dropoff vs needed anchor stops and pickup->dropoff, reuse base edges and deduplicate requests; batch with provider cell limits, cap concurrency per worker. Avoid full NxN matrix across all candidates if only candidate-to-base pairs needed. Repeated stop point distinct stop IDs. If unreachable edge -> no plan, if provider unknown -> retry/budget partial not falsely infeasible.

For time-independent matrix simulation start at actual/plan time, for each stop:

```
arrival[i] = departure[i-1] + drive[i-1,i]
serviceStart[i] = max(arrival[i], windowStart[i])
departure[i] = serviceStart[i] + serviceDuration[i]
require departure[i] <= windowEnd[i]   // proposed definition; agree first
```

Include waits, loading/unloading, breaks/rest policy, final deadline, prior order promises; non-driving work consumes time. If legal rest constraints unknown, mark unsupported/block automatic acceptance for relevant commercial vehicle classes. Baseline and candidate compare same start time and model. Keep best feasible insertion pairs per candidate (e.g. 3–5, budgeted); don't discard all alternative placements because first best route packing fails. For matrix approximation exact route may differ; final validation after route call. Time-dependent traffic, ferry schedules, provider restrictions: document limitations; do not promise live ETA. Driver's max detour both distance/time enforced against committed baseline; allow negative delta if route model produces improvement but verify no regression in existing commitments.

### 9.5 Stage 3 — timeline capacity / compatibility

For each candidate insertion, simulate pickup/delivery events. At pickup add all pieces; at delivery remove them. For every leg between consecutive stops compute onboard cargo set and `sumMass`, `sumVolume`, residual, gross mass incl tare/fuel/driver if modeled, temperature compatibility, hazard segregation. Require `0 <= sumMass <= payloadLimit`, `sumVolume <= bodyVolume`, `gross <= limit`, all overlapping load compatible. At same coordinates pickup/delivery distinct operations; order affects capacity (delivery-first only if allowed). Old and new order deadlines respected. Track min/max per leg and onboard sets for packing. Sum volumes is necessary not sufficient. If all legs feasible by scalar bounds, pass to solver. This stage CPU-cheap and may precede exact network calls where timeline known; pipeline instrumentation decide optimal order.

### 9.6 Stage 4 — 3D packing + final routing

Run §10 for promising insertion plans with per-plan CPU/time budget, cancellation, deterministic ordering. Require verified feasible packing for all relevant stages. Route provider computes full ordered stop route under conservative truck parameters, compare exact distance/time; run schedule simulator again and validate all commitments, recompute profit. If final route ETA invalid, try next insertion. If route-dependent change affects stop order/onboard constraints, rerun packing; never reuse plan without hash/version match. Keep top K (e.g. 20) and explain warnings/filters. Budget can lead to `Partial` not silently empty result. Save route geometry, schedule, packing hash, route/profit data once, not query provider per UI render. Use stable sorting score descending then cargoId/planHash. Stage counters: scanned, cheap rejected, unreachable, time violation, capacity violation, no packing found, manual review, successful, provider error.

### 9.7 Profit and ranking

Incremental profit, not total trip revenue: `offerPrice - (deltaKm * variableCostPerKm + deltaDrivingHours * laborCostPerHour + deltaWaitServiceHours * timeCost + deltaTolls + handlingCosts + other agreed incremental costs)`. Costs may already include fuel/maintenance/labor; do not double count. `deltaKm` meters/1000; decimal exact rounding at currency boundary; existing route cost subtracted from new route cost using identical model. Tolls unknown -> unknown/estimated flag, not zero disguised as accurate. Price missing -> `profit=null`, ranking strategy documented; no FX conversion without rate/source. Cost model per vehicle/trip; default explicit driver-configured rates, no fabricated profit.

Hard constraints gate ranking. For remaining plans proposed normalized score (weights configuration and versioned): 0.45 margin score + 0.25 detour score + 0.20 schedule slack score + 0.10 utilization gain. Normalize with fixed caps or monotone functions (not min/max of arbitrary candidate batch); treat missing profit with separate group or neutral explicitly flagged, avoid ranking unknown as highest. Show raw profit/detour/time/slack; driver can sort. Rating/fairness only after product agreement; no sensitive attributes. Profit priority and bounds configurable. Combined multi-cargo optimizer later: pickup-delivery VRPTW, capacity dimensions and OR-Tools Routing/CP-SAT with packing subproblem; OR-Tools does not magically solve 3D packing/access/axle geometry. Start with incremental single-addition and full set validation; global optimum not claimed.

### 9.8 Pseudocode, budgets and complexity

```text
match(job, ct):
  snapshot = readVersionedTrip(job)
  base = validateAndComputeBaseline(snapshot)
  candidates = geoRepository.streamCandidates(base.remainingLine, bounds, cursor)
  results = bounded topK
  for batch in candidates until deadline:
    eligible = cheapStaticFilter(batch, snapshot)
    matrix = routing.matrixForAnchors(eligible, base.stops, profile)
    for cargo in eligible in bounded parallel workers:
      plans = enumeratePickupDeliveryInsertions(base.stops, cargo, matrix)
      for plan in promising(plans):
        if !scalarTimelineFeasible(plan): continue
        if !simulateWindows(plan, matrix): continue
        packing = solver.solve(snapshot.onboard, plan, budget, ct)
        if packing.status != Feasible: recordReason; continue
        if !verifier.verify(packing, plan): failAndAlert; continue
        exact = routing.route(plan.orderedStops, profile)
        if !finalValidate(exact, packing, snapshot): continue
        results.add(scoreAndVersion(exact, packing, cargo))
  persistJobResult(results, completeness, stageCounters)
```

Complexity roughly O(C × n² × n) naïve schedule simulation after matrix for C candidates/n stops; optimize prefix/suffix bounds and early cutoffs after benchmarks. 3D packing combinatorial NP-hard; no fixed latency guarantee independent of input. Configure max items (expanded quantity), stops, candidates, matrix cells, per-candidate packing budget and per-job deadline; reject inputs above validated limits with clear errors or manual workflow, never silently truncate boxes. Suggested initial job budget 30 s, max 100 expanded boxes, max 20 pending stops, max 1000 candidate scan, bounded concurrency (e.g. 2 CPU-heavy tasks per dev worker) — only after load test adjust; not promises. Dedicated worker queue and backpressure; limit concurrent jobs per driver; resource CPU/memory cap and cancellation token. Use benchmark profiles small/medium/worst-case; never async Task.Run per request unbounded. Store `job.asOf`, progress/counters, error classification and retryable state; stale when trip version advances.

## 10. 3D-упаковка и безопасность загрузки

### 10.1 ADR-004: 3D heuristic with independent verifier

Original Best Fit Decreasing/MaxRects needs clarification: classic MaxRects is **2D**; use only for floor/layer packing if explicitly restricted, not as full 3D. Choose axis-aligned 3D extreme-points / maximal empty spaces with Best-Fit Decreasing ordering. Heuristic cannot prove infeasibility in general; `NotFoundWithinBudget` not `ProvenInfeasible`. Exact rejection if one box no allowed orientation fits body/door, mass exceeds limit etc. Positive result must pass independent verifier. No unsafe simplifications hidden behind Feasible. All relevant physical checks implemented before public MVP release; physical loading still verified by driver/professional, software not certified load plan.

Coordinate system x=longitudinal from front bulkhead (x=0) toward rear doors (x=L), y from left side, z upwards from floor. Units mm, grams. A placement = item instanceId, x,y,z, orientation (allowed subset of six axis permutations), actual extents, pickupStopId, deliveryStopId, supports IDs. Boxes axis-aligned, rigid bounding volumes; irregular cargo requires conservative bounding box + handling rules, unsupported shapes -> manual. No rotate upright-only items onto side; no stacking fragile or non-stackable. Include wheel arches/internal obstructions if present as excluded boxes. Tie-breaking deterministic. Input hash includes vehicle geometry/doors/axes, dimensions, cargo constraints, onboard placements, stop sequence, algorithm version, policy config. Result all stages, residual volume, warnings.

### 10.2 Solver procedure

1. Expand grouped quantities to individual immutable items, validate limits/checked arithmetic, load fixed onboard placements. Determine delivery priority (later-delivery cargo can be placed deeper, earlier nearer usable doors), sort by delivery descending, then volume/footprint/mass descending with deterministic IDs; try multiple orders within budget because chronology may constrain loading.
2. For each pickup stage, keep already onboard placements fixed (no arbitrary rearrangement). Place new pieces sequentially in candidate extreme points `(0,0,0)` and points adjacent to placed item faces/obstacles, prune dominated/out-of-bounds points; or maintain split/pruned free cuboids. For each allowed orientation: body inclusion, no overlap (half-open intervals), door passage, unobstructed loading path, support/load-bearing constraints, hazard/temperature compatibility, axle reactions, unload access for future stops. Candidate score favors small wasted space, stable low center of mass, accessibility for earlier deliveries, axle balance; score cannot override hard constraints. Deduplicate candidates and backtrack boundedly when greedy choice fails. Add clearance configurable from cargo/vehicle/handling type; not zero by default without policy.
3. At delivery stage remove only that order's items if path feasible. Do not assume cargo can be teleported or moved through other cargo. Existing remaining boxes must remain supported/stable and axle load valid after removal. Recompute support graph after each removal. No repacking mid-trip unless explicit approved loading procedure with time/cost and revalidation; first implementation prohibits repositioning existing boxes.
4. After each loading/unloading operation and each leg, verifier checks stage set matches expected onboard IDs, geometry, door path, load support, order precedence, segregation, capacity and axle limits. Save placements and handling order. If unknown technical parameters -> NeedsManualReview, no automatic acceptance.

### 10.3 Geometry and access checks

For each box, `0 <= x`, `x+dx <= L`, analogous y/z, account clearances and obstacles. Collision test: two AABBs overlap iff positive overlap on all three axes; touching faces allowed only if required clearance policy permits. Broad phase grid/spatial index only after profiling, exact AABB always applied. Loading/unloading uses simplified conservative swept AABB along a permitted straight insertion/extraction path through rear/side/top door opening (actual door offsets, not just width/height); path must stay in usable opening/body and not intersect remaining boxes/obstacles. Lifting/top loading requires support/equipment and vertical path; door width/height alone insufficient. If required maneuver cannot be proven under supported model, mark NotFoundWithinBudget/NeedsManualReview, never Feasible. Test rear, side and top loading; use correct axis and opening plane. For same-stop multiple pieces choose a valid sequence, verify each swept path; stacking removal order top-first unless other valid access. Need actual handling-equipment clearances/turn radius if loading requires rotation inside, unsupported path -> manual. No single simplistic LIFO criterion for side doors.

### 10.4 Stability, support, temperature, hazards

Floor placement z=0 supported. Elevated item requires sufficient coplanar contact on lower item's top faces, support polygon contains projected center of mass; for conservative MVP require full footprint support on one or a union of stable coplanar allowed surfaces (validated union, no overlap double count), no bridge across unsupported gaps unless explicitly certified. No support on non-stackable or fragile top; max supported mass checks recursive load transfer, not only immediate box. For multi-support distribution unknown, conservatively assign worst-case or reject; if known physics use documented distribution and validate cumulative load. Check floor load per area if required spec; unknown -> manual. Dynamic forces/load securing, friction, center-of-gravity bounds, acceleration and tie-downs require real vehicle/load parameters and professional review; do not claim certified roadworthiness from static boxes. Temperature ranges intersect during overlap and vehicle can maintain actual range; single compartment unless partition explicitly modeled. Hazmat not boolean only: class/UN code as needed, permitted vehicle, segregation matrix, applicable regulation; without approved rule set do not auto-accept hazardous cargo. Fragile handling flags enforce allowed orientations/stack, clearance. Define validation metadata `verificationCoverage` and reasons.

### 10.5 Axle load calculations

Number of axles alone is insufficient. Need axle/support locations, tare reactions (or tare center of gravity), axle/group max loads, allowable total mass, vehicle combination geometry and cargo CG assumptions. For simple rigid two-support model with positions a and b (x axis), cargo piece mass m with center xc, incremental reactions in mass-equivalent units:

```
rearIncrement = m * (xc - a) / (b - a)
frontIncrement = m - rearIncrement
frontTotal = frontTare + sum(frontIncrement)
rearTotal = rearTare + sum(rearIncrement)
```

Ensure b>a, finite nonnegative reactions, total mass/limits, min steering axle load and legal limits if applicable, conservative rounding/margin. Piece CG defaults to geometric center only if sender certifies homogeneous load or provides actual CG bounds. Check both loading and unloading sequences, per-leg loads; no overloaded transient stages. Multi-axle statically indeterminate distributions, articulated truck/tractor-semitrailer, suspension load sharing require validated group model (e.g. manufacturer-supplied load share and kingpin/support geometry); do NOT divide weight evenly by axle count. Implement `IAxleLoadModel` with `RigidTwoSupportModel` and validated `AxleGroupModel`/`ArticulatedModel` when specification agreed; unsupported configurations return NeedsManualReview. Legal axle limits depend on jurisdiction, wheelbase, road; select policy and source in ADR; route graph tags incomplete. Need independent professional validation, driver checks actual scale measurements if required. Without data do not auto-confirm.

### 10.6 Core contracts and test vectors

```csharp
public interface IPackingSolver
{
    PackingResult Solve(PackingInput input, PackingSearchBudget budget, CancellationToken ct);
}
public interface IPackingPlanVerifier
{
    VerificationResult Verify(PackingInput input, PackingPlan plan);
}
public enum FeasibilityStatus { Feasible, ProvenInfeasible, NotFoundWithinBudget, NeedsManualReview }
```

Pure functions; verifier does not call solver scoring or trust its computed mass/geometry; recompute from input. Cases: body 4000×2000×2000, two boxes 2000×1000×1000 can fit geometrically; door smaller than allowed oriented box -> reject; 2× cube 1200 in width 2000 and length 2000 with height 1000 -> individual height impossible; total volume smaller than body but shape incompatible; rotations only XY allowed; support full/partial; heavy upper load over support capacity; rear unload path blocked by later order; side loading succeeds when allowed; unload support removed before upper box -> reject; load accepted on non-overlapping legs despite total all-orders mass > payload; uneven axle loads despite total payload legal. Two-support synthetic a=0,b=4000, tare front/rear=2000kg each, cargo 1000kg at xc=3000: +250kg front/+750kg rear, verify limits; then remove box and recalc. Property tests: no overlap, within body, conservation of mass/reaction for supported model, all IDs exactly once per onboard stage, determinism, orientation and access valid. Small brute-force grid oracle for tiny instances validates heuristic positives and estimates missed feasible solutions; no claim exact optimality. Benchmark boxes 10/30/100, difficult adversarial inputs, budgets and cancellation. Visualize plan in frontend via 2D slices/optional 3D (Three.js) only from verified data; driver sees order and actual dimensions. Need acceptance with real vehicle samples and domain expert; manual flow must document limitations, not bypass safety.

## 11. Транзакции и конкуренция

### 11.1 Критический случай: два водителя нажали «взять»

Recommendation is read-only hint, not reservation. `AcceptRecommendationCommand` (A) uses B's validator to recompute exact plan outside DB locks; snapshot read and versioned, no external calls inside transaction. Do not hold transaction while calling Geoapify/packing. Return conflict if recommendation stale/expired or plan economics/stops changed; user must see and accept new plan. Need safe transaction on same physical PostgreSQL connection across Orders, Cargo, Trips (and vehicle eligibility as necessary). One scoped `NpgsqlConnection` opens transaction; contexts configured to use same connection and `UseTransactionAsync` on common `DbTransaction`; Dapper explicit transaction. EF cross-context requires same DbConnection/DbTransaction and sequential access; no parallel use of connection, no nested transaction. Coordinator owns commit/rollback. If cross-context setup cannot be safely implemented, use one internal write DbContext for critical coordinator with explicit module-owned ports/SQL, record ADR; do not emulate distributed transactions with unrelated SaveChanges. Module handlers never publish to Rabbit before commit.

Protocol (all command paths use same lock order e.g. vehicle -> trip -> cargo -> order; sort IDs within type; expiration/cancel/confirm acquire same order, read IDs outside then recheck):

1. Read actor, recommendation, current snapshots, recompute/revalidate proposed plan and expected versions outside locks. Verify actor is driver, job and trip belong to driver, published cargo, permissions, vehicle spec and validity, time windows, route/packing versions. Obtain plan hash. Check recommendation validUntil. Existing order idempotency lookup can return exact stored response.
2. Begin short transaction `READ COMMITTED` + explicit row locks `SELECT ... FOR UPDATE` (or serializable with bounded retries; choose one and test). Insert/acquire idempotency key row with request hash and actor; if duplicate same body return stored result, different body 409. Lock affected vehicle/trip/cargo rows in fixed order; verify versions and state/expiration against server/DB time, pending hold absent, actor eligibility not changed under agreed synchronization policy. Vehicle spec update follows same lock order. User suspension during operation must serialize through relevant authorization version/lock if strict instant guarantee; otherwise define revocation window and do not claim instantaneous. Recheck all current data used by plan hash; if any mismatch rollback 409/412. No external I/O.
3. Create Order DriverFound, mark cargo Reserved(orderId,expiry), create trip capacity hold with proposed plan, write history + outbox + idempotent response in same transaction. Enforce unique partial index on active cargo and active trip hold. Persist versions increment. Commit. Concurrent transaction sees changed state or DB constraint; map to `CargoAlreadyReserved`/`TripPlanChanged`. No silent retry with different plan.
4. Shipper confirms before expiry: precompute validity outside locks if needed; lock same rows, verify reserve ownership/expiry/version & all relevant data, Order Confirmed, Cargo Assigned, Trip.CommitHold swaps active plan and increments version, outbox. If plan materially changed, release or request new confirmation explicitly; cannot accept different route secretly.
5. Expire/cancel: DB time recheck, update all three atomically, release hold and cargo back to Published if eligible, state history/outbox. Workers select due IDs with bounded batches and use same order locks; `SKIP LOCKED` for work claim not inconsistent lock order. Race confirm vs expire yields exactly one valid final state. Loading/delivery updates trip stop and order status atomically; capacity recalculated from actual onboard state, issue flagged if dimensions/weight differ, no ad-hoc override.

Concurrency scenarios: simultaneous accept same cargo different trips; same trip two cargo recommendations; trip updated during calculation; vehicle deactivated or dimensions changed; duplicate POST; expire vs confirm; cancel vs loaded; API crashes before/after commit. Test with actual PostgreSQL multiple connections, barriers and independent transactions, not EF InMemory. Deadlock retry for transient serialization/deadlock SQLSTATE with small bound and full transaction recreation; revalidate versions, no retry business conflicts. Idempotency response stores no sensitive payload beyond necessary, expiration at least client retry window, cleanup. Different endpoints same key independent by actor/operation. `If-Match` not substitutes for DB constraints. Reconciliation periodic query verifies reserved orders ↔ cargo ↔ holds, raises incident, no automatic destructive repair without business rule.

### 11.2 Outbox / Inbox

Outbox dispatcher leases rows in short txn via `FOR UPDATE SKIP LOCKED`, releases lock before network publish; publish persistent + confirms; mark published after confirm in new txn. Crash after publish before mark -> duplicate expected. Lease timeout/reclaim, attempt count, backoff and alert; publisher mandatory route handling; DLQ after policy not delete data. Consumers begin own transaction, insert Inbox unique key, update business projection, commit, ACK. If duplicate inbox -> ACK without effects. For Mongo use conditional upsert by version/id, event archive/rebuild; for external notification/file scanner effect reconcile attempt records. At-least-once, no end-to-end exactly-once claim. Job state durable in PostgreSQL, queue message is trigger; lease/heartbeat compare-and-swap and deterministic job result idempotency. Worker crashes -> requeue/reclaim; stale worker cannot publish results after newer lease (fencing token or job version check). Cancel job marks state; worker checks token/state and completion condition. Failed routing provider -> failed/partial with reason, retry bounded; never invalidate committed order because transient provider unavailable.

## 12. Frontend и UX

Next.js App Router, React, TypeScript strict, generated API client (e.g. openapi-typescript + typed fetch), TanStack Query for client server-state, React Hook Form + Zod for UX validation (backend authoritative). No global Redux unless justified; local UI state only. Use server components where appropriate, dynamic import React Leaflet client-only with proper cleanup, GeoJSON layers updated without recreating map. Server/client boundaries clear, no API secrets in `NEXT_PUBLIC_*`. Same-origin reverse proxy `/api` to ASP.NET; BFF optional, choose before implementing auth. Accessible labels, keyboard interaction, focus, loading/empty/error states, responsive desktop/mobile, localized ru default proposed. Debounce only own licensed autocomplete; no autocomplete to public Nominatim. Form address manual pin/confirmation; show UTC-local time zone explicitly, preview units conversion, server error by field.

| Feature / pages | Owner | Acceptance |
|---|---|---|
| auth/login/register/profile | A | verified flow, expired session refresh once, 401/403 UI |
| shipper/cargo/new, mine, detail/edit | A | groups of boxes, totals, dates/coordinates, publish/cancel, status |
| driver/vehicles/new, list/detail | B | full body/door/axle spec, verification, validation |
| driver/trips/new, detail/map | B | route preview, truck params, cost profile, stops, detour limit |
| driver/trips/[id]/matching | B | start job, polling with backoff/cancel, results, route before/after, per-leg capacity, ETA, profit/warnings, partial/stale state |
| orders/[id], lists | A | role-specific buttons, status/history, confirm/cancel, evidence; B adds map via shared component contract |
| tracking map/driver GPS UI | B | browser geolocation consent, batch, offline queue, stale timestamp, order-scoped subscription |
| documents/notifications/reviews/disputes/admin | A | upload/scan progress, access denied, in-app feed, dispute handling and audit |
| shared/ui/layout/auth-provider/API/client | A initial owner | shared shell, generated types, design tokens, error handler |
| shared/map | B | React Leaflet component `RouteMap({baseRoute,proposedRoute,stops,latestPosition,...})`, attribution |

Tracking web limitation: mobile browsers do not guarantee background GPS after tab closed/screen locked. No claim continuous fleet tracking via Next.js alone; show last update/stale, offline upload when active, future native/background service if required. User can stop sharing after trip, authorized time windows only. SignalR reconnect reauth/re-subscribe and initial snapshot fetch; live updates out of order ignored by timestamp/sequence. No map location leak through public URLs/analytics. Driver sees estimated incremental profit and route comparison before take; if 409 stale refresh and explain, do not auto-reserve. Shipper sees acceptance expiration countdown from server timestamps, not client as authority. UI distinguishes impossible / no solution found / manual review / unavailable provider. Test slow network and duplicate clicks.

## 13. Подключение технологий и запуск

### 13.1 Версии и зависимости

Baseline .NET 10 LTS (support through Nov 2028 per Microsoft); EF Core/Npgsql same compatible major 10, Postgres 16+ with supported PostGIS extension; choose exact supported patches together, pin SDK `global.json`, package versions in `Directory.Packages.props` and NuGet lock files. Node active LTS supported by chosen Next.js version, pin `.nvmrc`/`packageManager` and lockfile. MongoDB, Redis, RabbitMQ, S3-compatible images pin tested versions/digests, review licenses (including Redis/Mongo/MinIO editions), no `latest`. Do not blindly choose exact patch from examples; compatibility/security PoC and CI required. `dotnet list package --vulnerable --include-transitive`, dependency bot, SBOM, container scan. Package choices:

| Layer | Package / tool | Where |
|---|---|---|
| EF/Postgres | Microsoft.EntityFrameworkCore.Design, Npgsql.EntityFrameworkCore.PostgreSQL, Npgsql.EntityFrameworkCore.PostgreSQL.NetTopologySuite | infrastructure contexts |
| SQL | Dapper, Npgsql | read repos and explicit transaction coordinator |
| Validation | FluentValidation, FluentValidation.DependencyInjectionExtensions | Application/composition (call ValidateAsync; avoid synchronous MVC auto-validation for async rules) |
| Auth | Microsoft.AspNetCore.Authentication.JwtBearer, Microsoft.AspNetCore.Identity.EntityFrameworkCore | API/Identity infrastructure |
| Docs | ASP.NET Core OpenAPI package (`Microsoft.AspNetCore.OpenApi`), optional UI in dev | API |
| Cache | StackExchange.Redis | infrastructure |
| MQ | RabbitMQ.Client | messaging adapter (async API per pinned version) |
| Mongo | MongoDB.Driver | read projections |
| S3 | AWSSDK.S3 | Documents |
| Resilience | Microsoft.Extensions.Http.Resilience | Routing HTTP adapter |
| Logging | Serilog.AspNetCore, Serilog.Sinks.Console | hosts |
| Telemetry | OpenTelemetry.Extensions.Hosting, OpenTelemetry.Instrumentation.AspNetCore/Http, OTLP exporter; Prometheus via OTel Collector or supported exporter | hosts, collector |
| Realtime | ASP.NET Core SignalR, Microsoft.AspNetCore.SignalR.StackExchangeRedis if multi-replica | API |
| Tests | xUnit, Microsoft.AspNetCore.Mvc.Testing, Testcontainers.PostgreSql/RabbitMq/MongoDb/Redis, NetArchTest.Rules or ArchUnitNET, FsCheck | tests |
| Frontend | next/react/typescript, leaflet, react-leaflet, @types/leaflet, @tanstack/react-query, react-hook-form, zod, openapi-typescript, @microsoft/signalr, Playwright, Vitest | web |

Example bootstrap (run from agreed repo; solution name depends on SDK template defaults):

```bash
dotnet --info
node --version
docker compose version
dotnet new sln -n FreightPlatform
dotnet new webapi -n Freight.Api -o src/Hosts/Freight.Api --framework net10.0
dotnet new worker -n Freight.Worker -o src/Hosts/Freight.Worker --framework net10.0
dotnet new console -n Freight.Migrator -o src/Hosts/Freight.Migrator --framework net10.0
dotnet new classlib -n Freight.Cargo.Domain -o src/Modules/Cargo/Freight.Cargo.Domain --framework net10.0
dotnet new classlib -n Freight.Cargo.Application -o src/Modules/Cargo/Freight.Cargo.Application --framework net10.0
dotnet add src/Modules/Cargo/Freight.Cargo.Application reference src/Modules/Cargo/Freight.Cargo.Domain
# repeat template for other projects, add to .slnx, centralize versions before adding packages
# commands below illustrate package names; --version must match agreed central version if needed
dotnet add src/Modules/Cargo/Freight.Cargo.Infrastructure package Npgsql.EntityFrameworkCore.PostgreSQL
dotnet add src/Modules/Cargo/Freight.Cargo.Infrastructure package Npgsql.EntityFrameworkCore.PostgreSQL.NetTopologySuite
dotnet add src/Modules/Cargo/Freight.Cargo.Application package FluentValidation
# select/pin Next.js version, then scaffold in web/ with TS, App Router, eslint
```

Infrastructure project must be scaffolded before package commands. Central package management: `ManagePackageVersionsCentrally=true`, `<PackageVersion Include="..." Version="tested-version"/>`, `<PackageReference Include="..."/>`. Do not put fake placeholder versions into working project. Install local dotnet-ef tool manifest pinned to compatible EF Core version; `dotnet tool restore`. Example config:

```csharp
services.AddDbContext<CargoDbContext>((sp, options) => options.UseNpgsql(
    configuration.GetConnectionString("Postgres"),
    npgsql => npgsql.UseNetTopologySuite()
                     .MigrationsHistoryTable("__EFMigrationsHistory", "cargo")));
// For critical coordinated commands use configured shared scoped connection instead
// of independent connection strings, as described in §11.
services.AddValidatorsFromAssemblyContaining<CreateCargoValidator>();
services.AddOptions<GeoapifyOptions>()
    .BindConfiguration("Geoapify").ValidateDataAnnotations().ValidateOnStart();
services.AddHttpClient<GeoapifyClient>((sp, client) =>
    client.BaseAddress = new Uri("https://api.geoapify.com/"))
    .AddStandardResilienceHandler(); // configure one coherent deadline/retry policy, see §8
services.AddScoped<IRoutingProvider, GeoapifyRoutingProvider>();
services.AddScoped<IGeocoder, GeoapifyGeocoder>();
services.AddScoped<IAddressAutocompleteProvider, GeoapifyAutocompleteProvider>();
// Add cache decorators and shared provider budget in module composition root; never duplicate handlers.
```

EF geometry mapping `HasColumnType("geography(Point,4326)")`, NTS point X=longitude/Y=latitude; install extension through privileged setup migration. `UseNetTopologySuite` per provider, Npgsql data source with NTS mapping for Dapper. `HasDefaultSchema("cargo")`, entity configs `IEntityTypeConfiguration<T>`, indexes and check constraints in migrations; `.IsConcurrencyToken()` for version. Migration commands (example, after projects exist):

```bash
dotnet ef migrations add InitialCargo --context CargoDbContext \
  --project src/Modules/Cargo/Freight.Cargo.Infrastructure \
  --startup-project src/Hosts/Freight.Api --output-dir Persistence/Migrations
# production migrations through Freight.Migrator or reviewed migration scripts, not API startup
```

Implement `IDesignTimeDbContextFactory` if necessary, with dev configuration no embedded secrets; separate migration DB user. Migrator applies extensions/schema order, one process with advisory lock (or deployment exclusive job); CI creates empty database and upgrades previous release fixture. Expand/contract migrations for rolling deployment, no destructive changes without backup and rollback plan. No `EnsureCreated()` with migrations.

### 13.2 Docker topology and configuration

`deploy/compose.yaml`: postgres-postgis, mongo, redis, rabbitmq, object-storage, mailpit dev, optional scanner, api, worker, migrator, web, prometheus, grafana, OTel Collector. No compose.geo.yaml or map imports: external Geoapify HTTPS; test-only HTTP mock/replay in separate ScaleTest profile. Fake routes clearly labeled and unavailable in real Demo mode. Profile `observability`, `storage` if needed to fit laptop, but CI integration suite runs all required actual dependencies. Each service health check (`pg_isready`, Mongo ping, Redis ping, Rabbit diagnostics, actual S3 probe, HTTP health). Dependencies healthy before startup but runtime reconnect mandatory. Named volumes, internal network, expose only web/reverse proxy/API dev, Rabbit/Grafana UI localhost-only with auth, never publish DB ports in prod. API/worker multi-stage build SDK then aspnet/runtime non-root, read-only filesystem where feasible, resource limits, graceful shutdown, no root secrets. Docker Compose dev not HA production. Production TLS ingress + isolated network, backups; Kubernetes not necessary until evidence. Separate `.env.example` no secrets, `.env` gitignored, .NET user-secrets local, secret manager in prod.

Example env (values illustrative and must be replaced with actual credentials locally):

```dotenv
ASPNETCORE_ENVIRONMENT=Development
ConnectionStrings__Postgres=Host=postgres;Database=freight;Username=freight_runtime;Password=CHANGE_ME
Mongo__ConnectionString=mongodb://mongo:27017
Mongo__Database=freight_read
Redis__ConnectionString=redis:6379
RabbitMq__Host=rabbitmq
RabbitMq__Username=freight
RabbitMq__Password=CHANGE_ME
Storage__Endpoint=http://object-storage:9000
Storage__Bucket=freight-documents
Storage__AccessKey=CHANGE_ME
Storage__SecretKey=CHANGE_ME
Geoapify__BaseUrl=https://api.geoapify.com/
Geoapify__ApiKey=REPLACE_LOCALLY
Geoapify__RequestsPerSecond=4
Geoapify__DailyCreditBudget=2500
Geoapify__MaxConcurrency=4
Geoapify__IntegrationRevision=v1
# conservative Demo starting budgets; direct tiles share actual plan limits
NEXT_PUBLIC_GEOAPIFY_TILE_KEY=REPLACE_LOCALLY
Jwt__Issuer=freight-api
Jwt__Audience=freight-web
# signing key from secret store; no example real key
```

Actual hostnames/ports match chosen images and configs; Mongo/Redis auth/TLS enabled for shared environments, local sample intentionally illustrative. Use Options validation at startup, fail fast missing secrets, separate env settings, no runtime provider switching bypass. After bootstrap repo scripts must support:

```bash
docker compose -f deploy/compose.yaml up -d postgres mongo redis rabbitmq
# run object-storage/scanner/observability profiles as documented; no GIS container setup
# apply migrations as separate job
# build/start application after required services ready
dotnet restore --locked-mode
dotnet build --no-restore -c Release
dotnet test -c Release --no-build
cd web && npm ci && npm run lint && npm run typecheck && npm run build
```

Deliver actual Compose, Dockerfiles and setup scripts in Sprint 0/1; above is not a tested deployment manifest and does not invent image tags. README one command startup after `.env` and migrations, seeded demo users via explicit dev-only command, no default admin credentials in repo. No map dataset volumes; test fixtures small. On laptop choose lightweight dev profile; offline CI tests all required local components and mock external GIS.

## 14. Безопасность и приватность

- ASP.NET Core Identity password hashing, strong password policy and email verification, login throttling, lockout, password reset tokens one-time, no user enumeration. Access JWT short TTL proposed 10–15 min, issuer/audience/signature/expiry validation and key rotation (`kid`), HTTPS only. Refresh token cryptographically random, hashed at rest, rotate atomically, reuse revokes family, logout revoke. Admin MFA mandatory; role/verification/suspension checked server side on protected commands, not rely on stale role claims alone. Revocation policy documented. Do not implement custom crypto.
- Choose auth transport once: same-origin Next.js web, access token in memory (not localStorage), refresh HttpOnly Secure SameSite cookie restricted path where practical, refresh/logout CSRF origin/token protection; or BFF storing tokens server-side with protected session cookie. Do not mix insecure variants. CORS allow exact origins, no wildcard with credentials. CSP, HSTS prod, secure headers, no untrusted HTML, sanitize review/text, dependency scanning. SignalR auth token can be in query for WebSocket limitations: redact query logs, HTTPS, expire/revoke sessions and close unauthorized connections.
- Every endpoint checks ownership AND role/state; object-level authorization prevents IDOR, including list filters, job IDs, presigned URLs, GPS history. Admin policy granular: user moderation, document verify, dispute, audit. Do not expose private addresses/phone until authorized; exact GPS only to participating sender during allowed order state/time, no public map. Driver consent/notice and data minimization; jurisdiction-dependent privacy and transport law, retention/subject access/deletion policy required. GPS retention proposal 30 days raw, longer only lawful business need; documents/order retention legally agreed, no blanket indefinite retention. Audit redacted; delete/anonymize according to policy and legal holds. No real PII in test/seed data.
- Validate lengths/counts/ranges and nested payload sizes; request size limits, gzip/decompression limits, GPS batch max (e.g. 100 samples), rate limits by actor/IP; use parameterized SQL, no mass assignment, no secrets in exceptions. File upload maximum per type agreed, MIME magic check, AV scanner, quarantine, signed TTL 5 min, block executable/archive types by policy, checksum, private ACL, no user filename path, safe content-disposition, scan fail closed.
- Encryption TLS internal where deployment requires, at-rest storage encryption and backups, least privilege DB/storage accounts, rotate secrets. Operational endpoints (`/health`, `/metrics`, Swagger`) restricted as appropriate; liveness not expose detailed secrets. Threat model STRIDE: stolen refresh, IDOR, duplicate booking, forged GPS, malicious files, fake rating, worker abuse, provider SSRF, compromised admin, excessive query. GPS accuracy/mock signals advisory, never sole proof of delivery. Security acceptance OWASP ASVS baseline agreed, test common abuse and high-risk flows. No compliance certification claimed by design alone.

## 15. Производительность и эксплуатация

### 15.1 Цели (proposal, agree before load test)

Define reference environment (CPU/RAM/disks, dataset, network) in docs; measure before setting capacity claims. Initial workload fixture 100k cargo listings (e.g. 20k published), 10k drivers, 5k trips, 1M historical events/samples; scenarios mixed read/write and heavy corridor, not production promise. Candidate search SQL p95 <= 200 ms on stated fixture and hardware; normal non-provider CRUD p95 <= 300 ms, p99 <= 1 s at e.g. 50 RPS mixed load; matching submit p95 <= 300 ms, jobs p95 <= 30 s for bounded workload and <= 2 concurrent jobs per worker; GPS ingest p95 <= 500 ms per <=100 batch; tracking live target <=5 s from successful ingest; projection lag p95 <= 5 s; error budget proposed 99.5% service availability, define exclusions and measure. These are hypotheses, tune against benchmarks and do not misrepresent as achieved. Scale test 10/50/100 RPS, increasing workers, geocoder/route capacity separately, saturation point. If targets unmet optimize SQL/index/caching/algorithm first, then scale. No unbounded queries, uncontrolled fanout, N+1, full scans or synchronous external calls per card. Dapper vs EF benchmark meaningful hotspots, compiled queries only evidence. PostgreSQL pool bounded per replica, total connections below server capacity; no one connection per GPS sample. `AsNoTracking`, projection, keyset pagination, batch insert, dedup.

**15.1.1 ScaleTest independent of provider quota (mandatory for senior demo):** define workload separately for normal CRUD, indexed geo selection, candidate insertion, packing and GPS. Seed reproducibly with realistic geographic clusters/corridors, windows, capacities and distributions (not all points uniformly spread). For PostGIS use actual geography indexes and `EXPLAIN (ANALYZE, BUFFERS)` against 10k/100k/1M listings where hardware permits; compare rows scanned, index recheck, p95, cold/warm runs. Use same query and data seed, capture plan and machine specs; spatial index alone not proof of speed on broad corridors. For matching, vary C=100/1000 candidates, n=4/12/20 pending stops, expanded items 10/50/100; report insertion pairs, rejected by stage, route/matrix calls, CPU seconds, allocations, heap, queue delay, time to first/final results, completion/partial rate. Measure bounded parallelism at 1/2/4 workers under real database and queue; separate service time from wait time. Compare baseline exhaustive small cases against optimized heuristic to measure missed feasible matches; no claim optimality. Add stress on double acceptance and expiry races, SQL deadlock retry, projection backlog/replay, GPS batch burst, Redis unavailable. k6 against own API only; provider HTTP emulator has configurable latency (e.g. 50/250/1000 ms, not measured provider SLA), errors/429/timeout, directed matrix and route fixtures; zero-latency run isolates internal bottleneck, realistic run exercises backpressure. Distinguish results from real GIS smoke. Test accounts, synthetic loads only. Capture throughput, p50/p95/p99, errors, CPU/RAM, pool/queue depth, cache hit, number of provider calls per job and output correctness. Stop test when resource limits hit, document results rather than claim high-load proof. Do not reduce search quality simply to fit free credits; job/candidate/packing budgets remain independent resource and UX controls. When limit reached return Partial with reason and evaluated count; make continuation/retry possible, no silent false negative.

**15.1.2 Optimization priority:** (1) SQL indexes/projection and eliminating N+1, (2) cheap physical bounds and selective corridor filters, (3) directed sparse matrix and reuse of identical edges, (4) insertion pruning and incremental prefix/suffix simulation, (5) packing only promising feasible plans and independent verifier, (6) asynchronous jobs, resource isolation and cancellation, (7) only then horizontal scale/partitioning. Benchmark each change with correctness regression and same fixture. A owns DB/query/race and projection tests, B owns matching/packing/provider benchmarks, both review evidence. Keep separate thresholds for real external quota vs internal CPU/latency/queue budgets.

### 15.2 GPS ingestion and scaling

Batch sample 5–15 s active (configurable based on need/consent), locally bounded offline queue with retry/backoff, client IDs persist until acknowledged. Validate timestamps acceptable skew and session/driver/trip ownership, lat/lon and accuracy, mark anomalies; unique `(tripId,deviceId,clientSampleId)` in unpartitioned dedup or partition-compatible key with retention. Server transaction batch insert samples, conditional update latest where `recorded_at` newer (tie-break sampleId/receivedAt), outbox/live fanout bounded. Postgres partition monthly/day when measurements justify (unique constraints include partition key, separate dedup needed), retention drop partitions after legal policy. Redis latest cache optional, source DB. SignalR groups per order, auth on join and revocation when closed/expired; multi-node Redis backplane or other authorized fanout, reconnect gets snapshot. Sender sees timestamp and stale/unavailable status. Use backpressure, no GPS queue amplification to all consumers. Track sample/sec, rejected, lag, fanout, offline. Separate Tracking DB/service only when write volume or retention independently warrants it.

### 15.3 Observability and operations

Serilog structured JSON stdout, correlationId, traceId, module/operation/duration/status; redact addresses/tokens/contact/GPS coords, no PII in high-cardinality metrics. OpenTelemetry spans HTTP, SQL, Rabbit, provider, matching stages; propagate context. Prometheus via collector/scrape, Grafana dashboards: request rate/errors/duration, DB pool/slow queries/locks/deadlocks, Rabbit queue depth/oldest age/retries/DLQ, outbox lag, matching stage rejection and CPU/memory, route latency/errors/cache, Mongo projection lag, GPS ingest/live lag, storage scanner failures, auth failures. Alert thresholds agreed; logs centralized (e.g. Loki optional) not only console in production. Health endpoints `/health/live` process, `/health/ready` critical deps; optional provider failure degrades only affected use case; worker readiness separately. Tracing sampling and retention, metrics cardinality bounded (no userId/orderId labels).

Deploy API/worker stateless behind reverse proxy; rolling update compatible schema/contracts, graceful shutdown drains requests/consumers then nack requeue, job leases recover. Worker separate concurrency by queue (matching CPU vs notifications IO), autoscale based on queue age and CPU after measurement. Backups PostgreSQL PITR/WAL + periodic snapshots, Mongo projections rebuild plus backups if necessary, object store backup/versioning, GIS integration settings and sanitized fixtures reproducible, Rabbit state durable; Redis cache disposable. Proposed RPO <=15 min/RTO <=2 h only if infrastructure implements and drill proves; local compose no HA. Runbooks: provider down, DB locks, queue backlog/DLQ replay, stale projection rebuild, outbox repair, migration rollback, data restore, compromised token rotation, GPS stale, worker OOM. Quarterly restore drill proposal, first restore before senior demo. Production S3/data store licensing and patch policy tracked.

### 15.4 Extraction triggers

Do not create microservices prematurely. Extract Matching when CPU saturation/queue deadlines affect API despite separate worker; Tracking when GPS writes/retention require independent scale; Notifications when delivery dependencies/retries isolate; Billing once actual payments introduced. Preserve module contracts and events, own schema/data export, replace in-process ports with versioned APIs, move only when transaction boundary redesigned (e.g. reservation saga/compensation with authoritative ownership and idempotency, not distributed locks). Orders/Cargo/Trips core booking invariants best stay together until compelling reason. No shared DB writes by separate independently deployed microservices. ADR with measured bottleneck, failure model, migration/rollback and ownership before extraction.

## 16. Тестирование и приемка

Unit xUnit for domain transitions, validation, cost calculation, scheduling, packing/verifier; pure deterministic fixtures, fake clock, property testing. Integration Testcontainers real PostgreSQL+PostGIS, Rabbit, Mongo, Redis, S3-compatible fixture, migrations; use `WebApplicationFactory` with test auth only in tests, test actual JWT separately. No EF InMemory for relational/concurrency behavior. Contract tests OpenAPI/TS client diff, cross-module fake vs real implementations, event schema validation and backwards compatibility. Architecture tests enforce project/namespace reference graph, no Domain infra, no cross-module implementation refs, module endpoint registration. E2E Playwright through real stack with seeded verified roles, fake routing only deterministic CI, real geo PoC smoke separately. Load k6, profiling dotnet-counters/traces, EXPLAIN, test resource caps, chaos/fault injection where meaningful. Coverage target proposed >=80% line for Domain/critical Application, 100% meaningful branches for state/booking/packing safety invariants via cases (not gaming metrics). Coverage doesn't prove correctness. Every bug adds regression test. Automated CI/load tests no external public API dependence; real provider smoke opt-in.

| ID | Acceptance case | Expected result | Owner |
|---|---|---|---|
| AC01 | register/login/refresh reuse/roles/blocked actor | correct auth, no escalation, refresh family revoke | A |
| AC02 | invalid dimensions/quantity/window, publish valid multi-place cargo | 400/422, totals computed, event, version | A |
| AC03 | add vehicle door/axle/capability data; unverified vehicle | validated, matching/activation blocked until verified | B |
| AC04 | route with truck restriction and unreachable path | provider warning/error, no car fallback; geo PoC evidence | B |
| AC05 | cargo near corridor vs far, time window and direction/order | indexed filter, exact stop sequence and ETA, reasons | B |
| AC06 | same volume but impossible shape, allowed rotation, door obstacle | verifier rejects invalid, feasible plan visible | B |
| AC07 | blocked unloading, unsupported stacking, axle overload despite total capacity | no Feasible, manual/reject reason | B |
| AC08 | multiple sequential non-overlap orders vs overlapping overload | per-leg capacity correct | B |
| AC09 | detour/time/waits/profit and unknown toll/price | consistent units and unknown explicit | B |
| AC10 | two drivers accept one cargo simultaneously | exactly one active reserve; no orphan hold | A+B |
| AC11 | same trip two concurrent accept; stale trip/vehicle/cargo version | one hold / 409, no overwritten plan | A+B |
| AC12 | duplicate idempotency same/different payload; confirm vs expiry | same response/409; exactly valid state | A |
| AC13 | load -> transit -> delivered -> closed; illegal jump/other actor | correct state/history, 409/403/404 | A+B |
| AC14 | GPS duplicate/out-of-order/offline/stale and unauthorized sender | latest monotonic, authorized only, no false delivery | B |
| AC15 | Rabbit duplicate/crash after publish/before ack, Mongo lag | idempotent effects, replay/rebuild, no double order | A+B |
| AC16 | malicious upload/scan failure, private doc access | quarantine, denied, no unauthorized URL | A |
| AC17 | review only closed order, duplicate, moderation/dispute audit | constraints, audit, correct rating | A |
| AC18 | Redis/Mongo/provider down | booking authority safe, degraded/503, no fake matches | A+B |
| AC19 | migrations fresh/upgrade, backup restore, docker startup | reproducible, documented recovery | A+B |
| AC20 | load fixture/job budget, DLQ, telemetry | measured SLO results, partial explicit, no unbounded resource use | A+B |
| AC21 | GPS privacy after close, JWT/CORS/CSRF/IDOR rate limits | denied/revoked, redacted logs | A+B |
| AC22 | map route before/after, coordinates, attribution, UI mobile/errors | correct visualization, no leaking private location | B |
| AC23 | admin management users/orders/documents/disputes | audited, normal rules enforced | A |
| AC24 | temperature/hazmat compatibility and missing physical data | incompatible rejected, unsupported marked manual, no silent pass | B |

| AC25 | Geoapify own-key smoke six endpoints, POI/incorrect admin fields, address manual confirmation | all endpoint smoke confirmed; normalized DTOs, unknowns preserved; key never exposed | B |
| AC26 | matrix asymmetry, different Routing vs Matrix estimate, 4 ordered stops, coordinate order | no reordering, exact route final, all legs checked, full geometry preserved | B |
| AC27 | quota/429/timeouts/invalid payload, cancellation, Redis outage | no hidden failures, bounded provider calls, typed status, no lock during network | B |
| AC28 | scale profile with real database/broker and controlled HTTP emulator | measured internal throughput/latency and correctness, no real provider load | A+B |
| AC29 | cross-border/unknown coverage, unsupported truck profile, toll unknown | no false domestic/safe confirmation, explicit warning/NeedsReview, no car fallback | B |

Definition of Done per issue: reviewed requirements and ADR if change; contract and ownership agreed; implementation + migrations + constraints; authorization/validation/idempotency as relevant; errors/observability; unit/integration/contract tests; no warnings/security critical findings; docs/runbook/config examples updated; UI including error states where needed; CI green; other developer reviewed; acceptance fixture/screenshots or test logs attached. Demo gate all agreed AC passed, product decisions closed, independent safety verifier tested with synthetic fixtures, load/security/restore evidence; expert real-world validation only for future commercial release; partial demos labeled. Team lead receives ADRs, architecture diagram, OpenAPI, ERD/data ownership, test and benchmark report, source/build instructions, known limitations and risk register. No claim absence of flaws without review.

## 17. Разделение работы и Git

### 17.1 Ownership

**A — бизнес-платформа, управление заказами и надежность данных.** Identity, Cargo, Orders, Documents, Notifications, Reviews, Administration, shared auth/API shell, PostgreSQL/migration/outbox coordination. **B — маршрутизация, автомобиль, вычислительное ядро и геоинтерфейс.** Fleet, Trips, Routing, Matching, Packing, Tracking, shared map, geographic infrastructure and performance. Both full-stack on own features. This division is by bounded context, not «one frontend, one backend», minimizing blocked work and conflicts. A has more CRUD/security/workflow, B fewer but harder algorithmic modules. Rebalance after first PoC based on actual workload; e.g. A may own Tracking history API or B take Reviews only via explicit ownership transfer. Do not casually edit other's module.

| Area | A | B | Shared integration |
|---|---|---|---|
| Repo/bootstrap | solution template, CI, API, shared auth/errors, migrator | Worker, test/geo templates, map shell | agree naming/project graph/config |
| Domain | users,cargo,orders,docs,reviews,admin | vehicles,trips,routing,matching,packing,tracking | DTO/contracts first |
| Persistence | identity/cargo/orders/etc migrations, outbox/inbox base | fleet/trips/matching/tracking migrations, spatial indexes | PostgreSQL coordinator, versions, event schema |
| Frontend | shipper/auth/orders/admin/docs/reviews | driver/vehicles/trips/matching/map/GPS | shared design/client generated by contract |
| Infrastructure | Rabbit base, Mongo projections, object store, CI | geo provider, matching worker, Redis/routing cache, tracking | compose changes coordinated, observability |
| Quality | business/security/concurrency | packing/geo/perf/property tests | integration/acceptance/demo review |

### 17.2 First contract freeze (both, before broad implementation)

PR0 one owner A, B reviews: repo structure, CI build, Directory.Packages.props, config naming, module template, shared primitives, command/query abstraction, OpenAPI error format, versions, auth `ICurrentActor`, code style, Testcontainers setup. PR1 B owner, A reviews: Routing/Fleet/Trips/Matching contracts and DTO fixtures; PR2 A owner, B reviews: Cargo/Orders/Identity contracts + events and reservation protocol. Define `CargoCandidateSnapshot` (units, capabilities, windows, version), `VehicleSpecSnapshot`, `TripSnapshot`, `RecommendationSnapshot`, `TripHoldRequest`, order access snapshot, event schema, fake providers. Compile and tests against stubs. Shared contracts changes via dedicated PR, no unilateral breakage; additive changes default. Generate TS client in one agreed PR/workflow; no both modifying generated file concurrently. Shared composition root registration per module extension, avoid central switch list conflict; one owner per host bootstrap file, both review. Split compose overrides by domain if helpful. Module schema migrations separate, shared extension order managed by migrator owner.

### 17.3 Work breakdown with dependencies and outputs

| Ticket | Owner | Work / deliverable | Depends on |
|---|---|---|---|
| A00 | A | repo baseline, .NET hosts, shared contracts, CI, architecture tests | both ADR0 |
| B00 | B | Geoapify smoke (six endpoints already checked); sanitize fixtures, verify quota/config and remaining truck/border cases, map contract | A00 naming; no local map import |
| A01 | A | Identity aggregate/profile, JWT/refresh, auth policies, test users, web shell | A00 |
| B01 | B | Fleet domain/DB/API/UI, dimensions/doors/axles & validation | A00 actor stub, B contract |
| A02 | A | Cargo domain/DB/API/UI, address form via fake IGeocoder, events | A00, B routing contract |
| B02 | B | Routing adapters, normalized route/matrix, geocoder, caching, map preview | B00 |
| A03 | A | Outbox/inbox/MQ, Mongo cards/history, projection lag/rebuild | A00, events agreement |
| B03 | B | Trips domain/DB/API/UI, versioned route/stop/hold ports (test against fake cargo) | B01, B02 contract |
| A04 | A | Orders lifecycle and transaction coordinator, idempotency, reserve with fake Trip/Matching | A02, A03, B contracts |
| B04 | B | Packing pure library/verifier, axle/load/door/support/path constraints, test vectors/benchmarks | B01 spec, product physical rules |
| B05 | B | Matching SQL projection, cheap filters, insertion/matrix/schedule/timeline/packing/rank/job worker and UI | A02 event schema, B02/B03/B04 |
| A05 | A | Documents upload/scan/private download/verification, admin integration | A01, object storage choice |
| B06 | B | GPS ingest/latest/history/SignalR, order access fake, UI and stale/offline states | B03, A order contract |
| A06 | A | Notifications, Reviews, Disputes/admin/audit, order UI | A03/A04/A05 |
| AB01 | both | real OrderCoordinator + B ports, race/expiry/stale tests, complete order/trip state consistency | A04 B03 B05 |
| AB02 | both | end-to-end UI/geo integration: actual addresses, route, matching, reserve, confirm, load, GPS, delivery, close/review | AB01 A06 B06 |
| AB03 | both | load/chaos/security/restore, docs, ADR review, release gate & team lead demo | all AC |

Each ticket split into PRs (domain+tests; persistence+integration; endpoint/contract; UI) if large. Work in parallel A01/A02/A03/A05 vs B00/B01/B02/B04, not wait on full implementation, use fixtures and stubs. Integration spike AB01 early using simplest valid packing/route fixtures to test transactions, not last day. Fake implementations only for tests/dev, never shipped as real data. A implements `ICargoReservationPort`, `IOrderReadService`; B implements `ITripReservationPort`, `IRecommendationReader/Revalidator`, `IGeocoder`, `IVehicleReadService`. A is owner of booking transaction, B reviewer of capacity invariants. B owns packing and route algorithms, A independent reviewer/verifier tests. Both own cross-module critical tests.

### 17.4 Git workflow (GitHub — confirmed)

Protected `main`, no direct pushes, require one other developer approval, green CI, no force push, squash merge or agreed rebase. Short-lived branches `feat/A-04-order-reservation`, `feat/B-04-packing`, `fix/B-...`; avoid long shared develop branch and huge PRs. Before work `git switch main && git pull --ff-only && git switch -c feat/...`; commit focused changes with Conventional Commits (`feat(orders): ...`), push branch, PR with linked issue, tests, migrations, screenshots/API sample, ADR/security notes, known limitations. Rebase own branch on current main (`git fetch origin; git rebase origin/main`) only if not shared; never rewrite main. Cross-module contract change separate PR first, update mocks and both consumers, then merge features. CODEOWNERS maps `src/Modules/Cargo/` etc to A, B modules to B, shared/host/deploy contracts both. Actual handles to insert; GitHub Free supports protected branches in public repositories; for private repositories enforced protected branches require a qualifying paid plan. Check Settings → Branches / Rules before coding. If unavailable, document the gap, require peer review by team policy and do not claim server-enforced protection; decide with lead whether to use eligible plan or approved public repository. Never make a private project public without permission. One owner edits each shared file per PR; generated OpenAPI/TS outputs CI diff, don't manually edit. CI steps: restore locked, format/analyzers, build Release, unit/architecture tests, integration with containers, frontend lint/typecheck/unit/build, OpenAPI breaking diff, migration fresh/upgrade, security scan/SBOM, E2E smoke; load/real geo in separate workflow, no public provider load. Artifacts test reports, coverage, OpenAPI. No secrets in commits, scan precommit/CI; if leaked rotate, not just delete commit. Issues board Todo/InProgress/Review/Done, one owner, dependencies and AC. Daily sync 10–15 min: contract changes/blockers/merge ordering; weekly demo of integrated slice; no deadlines invented without availability.

## 18. Этапы, ADR, риски, вопросы

### 18.1 Milestones (not calendar promises)

M0 Architecture gate: decisions below, Geoapify smoke evidence, contracts, repo/CI, diagrams, package/license list. M1 Vertical slice: real auth + cargo + vehicle + route draft, deterministic matching stub used only test, database migrations, UI. M2 Safety core: route matrix/insertion/time windows, packing verifier and supported physical models, authoritative booking transaction/races, outbox integration. M3 Full journey: shipper confirms, status history, tracking, docs, notifications, review/dispute/admin. M4 Demonstration gate: all agreed functional AC and internal load/security/restore tests, runbooks, evidence and known coverage limits; real-world safety expert validation and production-readiness are future gates only. Incomplete milestones can be shown internally as engineering progress, not marketed as complete product.

### 18.2 ADR register (one file each: context/decision/alternatives/consequences/tests/status)

- ADR-001 Modular monolith, Clean Architecture + pragmatic CQRS, no microservices now (proposed).
- ADR-002 Geoapify six API smoke passed, React Leaflet, PostGIS/NTS; provider-independent ports, actual quota only in infrastructure, no self-host GIS (selected; remaining acceptance cases §8).
- ADR-003 Indexed corridor/static filters -> matrix insertion/time -> per-leg capacity -> 3D -> exact route/rank (proposed).
- ADR-004 3D extreme-points + independent verifier, conservative physical models, no false feasibility (proposed, safety gate).
- ADR-005 PostgreSQL authority, separate schemas; Mongo projections and Redis cache (proposed).
- ADR-006 One atomic booking transaction with row locks/unique constraints/versions/idempotency, outbox/inbox (proposed).
- ADR-007 Auth/refresh transport, roles/MFA, data retention and jurisdiction (open).
- ADR-008 shipper confirmation (CONFIRMED); exclusive 15-minute reserve and one pending per trip (PROPOSED, open).
- ADR-009 trip cost/ranking and ETA/driver rest constraints (open).
- ADR-010 all cargo and vehicle types in product scope (CONFIRMED); coverage of specific loading/axle/hazmat models, professional validation and manual workflow (OPEN).
- ADR-011 dependency versions/license/object-storage images, hardware, deployment budget (open).
- ADR-012 Russia-wide geography (CONFIRMED); external provider coverage, country policy and long-route verification (OPEN for foreign transit).
- ADR-013 sender sets price and external payment (CONFIRMED); RUB-only, fixed price and cost defaults (PROPOSED).
- ADR-014 incremental matching, one new cargo against all committed/held and onboard loads (CONFIRMED).
- ADR-015 GPS continuity and devices (OPEN); provider-independent ingestion and browser foreground prototype (PROPOSED).
- ADR-016 GitHub monorepo (CONFIRMED); visibility, plan and enforcement settings (OPEN).

### 18.3 Risk register

| Risk | Impact | Control / release gate |
|---|---|---|
| Incomplete OSM restrictions/addresses | unsafe route or poor matching | representative GIS smoke/fixtures, warnings, driver validation, no guarantee; alternative licensed provider if needed |
| Unverified physical model | unsafe loading/axles | verifier, explicit data/coverage, professional validation, block unsupported |
| Race/double booking | severe business loss | DB atomic transaction, unique constraints, version and race tests |
| Projection lag / queue duplicate | stale UI / duplicate effects | authoritative revalidation, outbox/inbox, rebuild, lag metric |
| 3D search cost | long job/CPU saturation | early filters, deterministic budget, partial status, worker backpressure |
| External GIS unavailable / quota / changed response | affected matching/geo features | cache and circuit breaker, quota policy, typed errors, replay fixture and provider abstraction |
| Free API / license change | availability/cost/terms | maintain attribution, actual Demo quota guard, alternative provider ADR; stress only emulator |
| GPS browser background | inaccurate tracking | stale markers, disclose limits, native app if continuous tracking required |
| Scope too large for 2 devs | late integration | contracts-first, vertical slices, A/B ownership, no hidden omitted release requirements |
| Security/PII leak | high | owner policies, private storage, retention, redaction, tests/incident plan |
| Wrong cost/ETA assumptions | bad driver decision | inputs explicit, unknown flags, no fake traffic/tolls, versioned rank |

### 18.4 Questions requiring product/team lead decision (do not skip)

**Blocking before coding detailed business logic / geographic PoC:**

1. Market confirmed: Russia-wide, Demo only. Decide permitted transit outside Russia/ferries, RUB-only and Russian UI defaults. Test long routes and country verification (see §8, §18.5). No local map import.
2. Business users individuals or companies? Driver owns vehicle or works for carrier? Can same account be shipper and driver? Required identity/license/vehicle documents, verification owner and contact disclosure?
3. Shipper confirmation is confirmed. Decide exclusive temporary reserve vs several simultaneous applicants; proposed exclusive 15 min reserve + one pending hold per trip; agree actual duration, cancellation rules, disputes and auto-close.
4. Sender sets price, payment outside platform (confirmed). Decide fixed price vs subsequent negotiation, RUB-only, cost inputs (fuel, maintenance, tolls, time, taxes, empty return). Define incremental estimated profit; no payment confirmation from platform.
5. Does route always have final destination/time? Can driver deviate/reorder previously confirmed stops? Start matching while already driving? Single new cargo per recommendation is confirmed. Preserve existing commitments and actual onboard state; decide frozen stop horizon and replanning during active driving.
6. What detour tolerance (distance and time), time windows meaning (arrival vs completion), service/waiting duration, drivers' rest and working hours? Do we need toll avoidance, road restrictions, real traffic? Proposed static ETA with explicit no-live-traffic warning; regulatory policy must be set.
7. All cargo and vehicle types are confirmed product scope. For irregular, long, bulk, liquid, oversize and articulated configurations define verified geometry/handling models and an approved special-case workflow; Is stacking allowed, max top load, center of gravity, loading equipment, clearance, packaging standard, separate temp zones? Provide real examples of cargo and vehicles. Door openings offsets, axle positions/group weights/tare/manufacturer model are mandatory for automated axle checks. Are articulated/semitrailers expected? What safe handling model to implement and who validates? Hazmat classes/segregation and permissions required, not a boolean. Unknown -> manual, no auto booking.
8. GPS: web foreground enough or continuous background mandatory? Device source/consent/retention and sender visibility? Proof of pickup/delivery (photo, signed document, code)? Need offline operation? Browser cannot guarantee continuous background.
9. Demo only confirmed; estimate peak workload for ScaleTest, choose maximum pieces/stops, GPS update rate, target latency, reference hardware and test resource budgets. No production HA or server purchase for defense; actual scale claims require benchmarks.
10. GitHub monorepo confirmed. Repository visibility, plan, CI availability, actual skill split/time and existing repo files? Does senior require every listed technology used immediately? This draft uses all agreed technologies purposefully (EF writes/Dapper read, Postgres SoT/Mongo projection/Redis cache/Rabbit async). No arbitrary extra microservices, no paid API. Exact framework/package versions and storage edition pin after PoC and security review.

Decisions for demo acceptance or, if explicitly marked operational/legal, for future public release: document types/limits/retention/verification, dispute evidence and SLA, review moderation, contact privacy, notification channels and retry, data deletion/backup RPO/RTO, admin access/audit, maps attribution/license review and terms, load limits and ranking weights. Record answers in ADRs and update tests/contracts. If a capability cannot be supported safely, escalate to team lead and amend signed scope transparently rather than claim completion.

## 18.5 Россия: геоданные, эксплуатация, юридические ограничения

**Объем модели — вся Россия, запуск — только закрытая демонстрация.** Geoapify хранит геоданные и рассчитывает маршруты; не импортировать PBF и не поднимать геосерверы. Проверены публичные адреса, маршруты и матрицы в §8; для всех регионов качество не доказано. Проверить часовые пояса, разрывы сети, паромы/сезонность, крайние координаты, доступ грузовиков к складу. Политика транзита через другие страны OPEN, предложенный default — не рекомендовать автоматически маршрут, пересекающий другую страну либо с неизвестным статусом границ. Не считать маршрут Москва → Владивосток внутренним только по начальной/конечной точке. Получать административные сведения и/или валидировать геометрию по авторитетному набору границ, тестировать пересечения и пропуски; окончательный критерий уточнить с тимлидом. Если маршрут не подтвержден, `NeedsReview`/`UnsupportedCoverage` без выдуманного ETA. Ручная проверка не заменяет доказательство безопасного размещения.

| Артефакт | Владелец | Что проверяем |
|---|---|---|
| `docs/geo/verification.md` | B | реальные smoke, дата, настройки, качество ответов, quota stats pending; без ключей |
| `tests/Fixtures/Geoapify/` | B | очищенные ответы и синтетические ошибки, contract tests |
| `docs/adr/0012-russia-coverage.md` | A+B | географические границы, неизвестные ограничения, транзит, стратегия замены поставщика |
| `docs/performance/benchmark-report.md` | A+B | тесты собственной системы с HTTP emulator, параметры среды, результаты и ограничения |

В Demo только синтетические профили, заказы, документы и GPS; публичные адреса для smoke без связи с реальными клиентами. Не отправлять персональные адреса, телефоны или реальные маршруты третьих лиц в GIS. Реальный коммерческий запуск не входит в задачи; 152-ФЗ, трансграничная передача, коммерческие транспортные нормы/разрешения, аудит безопасности, юридическая и физическая экспертная проверка — будущие гейты, если scope изменится. Не объявлять демо безопасным для реальной перевозки. Сохранять исторический снимок подтвержденного маршрута, `retrievedAt`, интеграционную версию, параметры и источник; фактическая версия набора геоданных поставщика может быть неизвестна. Пересчет не меняет подтвержденные обязательства без контролируемой процедуры. Attribution и условия внешнего API обязательны даже в демонстрации.

## 18.6 Нестандартные грузы и все типы транспорта: расширение модели

Согласованный объем широк. Разделяем регистрацию/описание объекта, расчет доступности и физически подтвержденный план. Не использовать единственный enum `Box/Other` + универсальный алгоритм упаковки. В Cargo хранится версия типизированной спецификации, в Fleet — конфигурация грузовых зон/модели опор, в Packing — стратегии и независимые проверки. Не создавать отдельные микросервисы ради каждой стратегии.

| Вид груза / кузова | Спецификация и стратегия | Проверки помимо веса/объема |
|---|---|---|
| Коробки, палеты / прямоугольный фургон | `CuboidGeometry`, `ExtremePointPackingSolver` | ориентация, опоры, доступ, оси, закрепление |
| Длинномер / бортовая платформа | `LongLoadGeometry`, `FlatbedLoadPlanner` | допустимый свес, точки опор/крепления, габарит в движении, разрешения |
| Цилиндр, рулон, бочка | `CylinderGeometry`, `CylinderPlacementValidator` | ложемент, ориентация, запрет качения, опоры и крепления |
| Неправильная твердая форма | `EnvelopeGeometry` либо проверенная составная геометрия | консервативная огибающая, центр масс, контактные поверхности, доступ и крепление; огибающая не подтверждает устойчивость |
| Жидкий / цистерна | `LiquidLoadSpec`, `TankCompartmentModel` | вместимость отсека, плотность, допуск, совместимость, допустимые степени заполнения/устойчивость |
| Сыпучий / самосвал | `BulkLoadSpec`, `BulkCompartmentModel` | плотность, объем, распределение массы, высота, условия выгрузки |
| Рефрижератор / многозонный кузов | `ThermalZoneSpec`, `TemperatureCompatibilityPolicy` | диапазоны по отсекам и участкам, независимость зон, санитарная совместимость |
| Тягач + полуприцеп, прицеп, автопоезд | `VehicleCombinationSpec`, `IAxleLoadModel` | взаимное расположение опор, седельно-сцепное устройство, масса и ограничения комбинации |
| Негабаритный, тяжеловесный, опасный или специальный груз | `SpecialTransportRequirements`, `TransportEligibilityPolicy` | документы/разрешения, оборудование, габариты, проверенные ограничения и нормативная совместимость |

Имена классов — проектные контракты, не утверждение, что модели уже реализованы или сертифицированы. Для неоднородных грузов и нескольких отсеков модель учитывает каждую зону и ее связь с дверями и оборудованием. Для перевозки животных/иных регулируемых категорий обязательна отдельная проверенная политика условий перевозки; объявление не дает автоматического допуска. Список типов расширяем без изменения существующих инвариантов. Не применять 3D packing коробок к жидкости, сыпучему грузу или креплению длинномера.

```csharp
public interface ILoadFeasibilityStrategy
{
    bool Supports(LoadPlanningContext context);
    LoadFeasibilityResult Evaluate(LoadPlanningContext context,
        PackingSearchBudget budget, CancellationToken ct);
}
public interface ILoadPlanVerifier
{
    VerificationResult Verify(LoadPlanningContext context, LoadPlan plan);
}
```

`LoadPlanningContext` объединяет снимки кузова/отсеков, оборудования, комбинации тягач-прицеп, грузы по участкам, остановки, фактическое состояние, версию политик. `LoadPlan` содержит типизированные решения по зонам, размещения или распределение, действия погрузки/выгрузки, независимую проверку обязательных ограничений и версии модели. `LoadFeasibilityStrategyRegistry` выбирает стратегию по типу груза и конфигурации автомобиля; для смешанных типов проверяется их взаимодействие в общей зоне. Нельзя считать два раздельно допустимых плана совместимыми без общей проверки. Статусы сохраняются из §5.7; неподдерживаемая комбинация возвращает `NeedsManualReview`, а не `Feasible`. Если выбранная эвристика не нашла план — `NotFoundWithinBudget`, это не доказательство невозможности.

Предлагаемый процесс специальных перевозок (не согласован): `SpecialTransportReview` с состояниями Pending/Approved/Rejected/Expired, снимками версий, документами, указанием компетентного проверяющего, проверенными ограничениями и сроком. Не делать кнопку админа, которая произвольно меняет результат solver на Feasible. Решение проверяющего — отдельный подтвержденный план/заключение в пределах разрешенной категории; при неполных доказательствах автоматическое назначение остается заблокированным. Требуется утвердить, кто вправе проверять специальные перевозки, форму доказательств, ответственность и момент допуска. Пока процедура не согласована и не испытана, специальный заказ может быть описан, но неподтвержденный план не резервируется автоматически. Это явная граница готовности, а не исключение из согласованного объема.

A: типизированный API Cargo, редактор спецификации, публикационные требования, workflow документов и специальной проверки, причины отказа. B: модели Fleet, стратегический реестр, проверяемые модели загрузки, независимые верификаторы и геомаршрут по профилю. Общий PR контрактов `CargoGeometrySpec`, `VehicleSpecSnapshot`, `LoadFeasibilityResult`, `SpecialTransportReviewSnapshot` до реализации. Схема БД: тип + версия спецификации, необходимые для индексов общие колонки, версионированный JSONB для специфических параметров; строгая валидация discriminator/version, миграции и тесты обратной совместимости. Не хранить все только в непрозрачном JSON. Дополнительные AC: нестандартная форма не считается прямоугольником без подтвержденной огибающей; несовместимые отсеки отклоняются; фура не проходит проверку с равным распределением по осям по умолчанию; неизвестная стратегия не может создать автоматический резерв; разрешение/версия устарели — перепроверка.

## 18.7 Правила подтверждения, стоимости и последовательного подбора

Согласовано: водитель обращается к отправителю, тот подтверждает; цена от отправителя; один новый груз за одну рекомендацию. Рекомендуемая конкретизация (требует согласования) — **exclusive request**, не аукцион и не список заявок на выбор: один активный запрос на груз, один неподтвержденный hold на рейс, TTL по часам PostgreSQL. 15 минут в §2.3 — начальное предложение, не договорный срок. Для асинхронного общения отправителей может быть слишком мало; выбрать по реальному UX и политике антиблокировки. При изменении решения на несколько претендентов необходим отдельный `TransportApplication` и отдельная политика емкости/выбора; не менять просто unique constraint на Order.

UI отправителя: входящий запрос → карточка водителя и машины, цена и сроки → подтвердить/отклонить → уведомление. UI водителя: рекомендация → отправить запрос → ожидание → подтвержден/отказ/истек → пересчитать выдачу. Кандидат, у которого уже есть резерв, не является опубликованным доступным грузом. Подтверждение атомарно закрепляет цену, заявку и план рейса. При отказе/истечении возвращаются и доступность груза, и удержанная емкость. Устаревший результат не принимается повторно; клиент получает 409 и актуальное состояние.

Последовательный подбор: рейс T версии 10 с обязательствами A,B → рекомендация C версии 10 → временный hold C → подтверждение и новая версия T → новый matching job уже с A,B,C. Старая рекомендация D версии 10 не применяется напрямую. Не суммировать независимо рассчитанные варианты C и D. Даже при повторном подборе груз может быть невыгоден из-за изменившейся остановки/времени или ограничений осей. Не блокировать уже принятый груз при неизвестной прибыли, но отображать, какие расходы не рассчитаны; для автоматической рекомендации можно использовать отдельный фильтр минимальной ожидаемой прибыли при наличии оценки.

Предложение по цене: `Money` в RUB, положительная сумма с двумя десятичными знаками, цена обязательна при публикации и не редактируется после резерва; редактирование до резерва инвалидирует версию. `Order.PriceSnapshot` хранится неизменно. Оплата происходит вне приложения, статус `Closed` означает принятую перевозку, а не доказанную оплату. `PaymentStatus`, Stripe, YooKassa, платежные вебхуки, кошельки и Billing не входят в текущий релиз. Цена и расчетный дополнительный доход не тождественны фактической прибыли; показывать предложенную сумму, затраты по компонентам, модель оценки, неизвестные платные дороги и итог с признаком полноты. Для исходного примера 18 000 RUB предложения, 4 500 RUB рассчитанных дополнительных расходов = 13 500 RUB предварительной прибыли только при заявленных предположениях.

## 18.8 GPS: решение отложено, контракт не блокируется

Предлагаем для первого интеграционного этапа browser foreground: `navigator.geolocation.watchPosition`, HTTPS, явное разрешение, отправка пакетами, bounded offline queue, server timestamps, SignalR для подписчиков, `lastSeenAt` и `positionAgeSeconds`. Веб не гарантирует обновления при блокировке экрана, закрытии вкладки, энергосбережении или отсутствии сети. Отправитель видит точку последнего получения, точность, время и статус актуальности, а не анимированный выдуманный автомобиль. Статусы перевозки не устанавливаются автоматически на основе GPS. При необходимости постоянного трекинга выбрать нативное приложение с разрешенным фоновым режимом либо телематический GPS-трекер/API; оба требуют отдельного PoC, а телематика может стоить денег. Все источники преобразуются в единый `GpsSample` и проходят авторизацию сессии, дедупликацию, проверку времени, точности и ownership.

A может реализовать `ITrackingAccessPolicy` через контракты Orders; B — `TrackingSession`, прием координат, историю, карту, без выбора устройства на старте. Непрерывный трекинг остается OPEN: до подтверждения не объявлять browser prototype полноценной непрерывной системой.

## 18.9 Первые действия команды в GitHub

1. Владелец репозитория подтверждает visibility и тариф, приглашает второго через Settings → Collaborators. Настроить main, PR, Actions и доступные правила; при невозможности enforced review зафиксировать ручной режим. Не публиковать рабочий код без согласия владельца.
2. A создает PR A00 с solution/CI/общими соглашениями; B ревьюит. B параллельно выполняет B00 Geoapify adapter evidence в отдельной ветке, не редактируя общие файлы до согласования. Для тестов использовать очищенные JSON fixtures; не коммитить API keys и большие сырые ответы без необходимости.
3. Оба утверждают PR общих контрактов, в том числе типизированную геометрию, цену, запрос подтверждения, версии плана и результаты проверки. A и B добавляют тестовые doubles по контрактам; фактические реализации никогда не подменять ими в production.
4. A реализует Identity/Cargo/Orders; B Fleet/Trips/Matching/Routing/Packing. Каждый владеет миграциями своего schema и UI своей вертикали. Не выполнять автогенерацию клиентского API независимо в двух ветках без согласованного базового OpenAPI.
5. Ранняя интеграция: создать груз → создать рейс → рекомендация с детерминированным тестовым провайдером → запрос водителя → подтверждение отправителя → обновление версии рейса. Затем заменить тестовый provider реальным, прогнать race tests и независимую валидацию физики. Этот тестовый slice не является готовым продуктом.

## 19. Источники

Architecture baseline and user-executed GIS smoke dated 06.12.2026. Other references are documentation, not evidence of running implementation. Terms/versions can change; verify before integration.

- Geoapify pricing: https://www.geoapify.com/pricing/ ; terms: https://www.geoapify.com/terms-and-conditions/ ; getting started: https://www.geoapify.com/get-started-with-maps-api/ .
- GitHub branch protection availability: https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/managing-protected-branches/about-protected-branches .
- Microsoft .NET releases/support: https://learn.microsoft.com/en-us/dotnet/core/releases-and-support (.NET 10 LTS).
- Npgsql PostGIS/NTS mapping: https://www.npgsql.org/efcore/mapping/nts.html ; PostGIS ST_DWithin: https://postgis.net/docs/ST_DWithin.html (geography meters, spatial index).
- Geoapify geocoding: https://apidocs.geoapify.com/docs/geocoding/ ; autocomplete: https://www.geoapify.com/address-autocomplete/ ; geocoding storage/attribution: https://www.geoapify.com/geocoding-api/ .
- Geoapify Routing: https://apidocs.geoapify.com/docs/routing/ ; Route Matrix: https://apidocs.geoapify.com/docs/routing/route-matrix/ ; tiles: https://apidocs.geoapify.com/docs/maps/map-tiles/ .
- React Leaflet: https://react-leaflet.js.org/ ; Leaflet: https://leafletjs.com/reference.html ; OSM attribution: https://www.openstreetmap.org/copyright .
- Geoapify OpenAPI: https://apidocs.geoapify.com/open-api/ ; provider Playground and actual user smoke evidence in §8.2.
- OR-Tools pickup/delivery: https://developers.google.com/optimization/routing/pickup_delivery ; time windows: https://developers.google.com/optimization/routing/vrptw .
- RabbitMQ confirms/acks: https://www.rabbitmq.com/docs/confirms ; reliability: https://www.rabbitmq.com/docs/reliability ; quorum queues: https://www.rabbitmq.com/docs/quorum-queues .
- MinIO community source and AGPL terms: https://github.com/minio/minio ; review compatibility/security before selecting production image.
- Microsoft EF cross-context transaction reference: https://learn.microsoft.com/en-us/ef/core/saving/transactions ; ASP.NET Core docs: https://learn.microsoft.com/en-us/aspnet/core/ .

**Final rule:** document is a baseline for review. A feature is considered complete only when implemented, integrated, tested, and verified against acceptance criteria. No team can guarantee zero defects by choosing an architecture; professional engineering means explicit assumptions, measurable checks, bounded failure modes, and transparent limitations.
