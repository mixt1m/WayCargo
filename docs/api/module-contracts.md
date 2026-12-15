# Контракты модулей WayCargo v1

Спецификация для первого контрактного PR A и B. Сигнатуры ниже — объявления C# в документации. Состояния, права HTTP, порядок блокировок и приёмку задаёт [ТЗ 2.1](../../FreightPlatform_TZ_Architecture_v2.1.md). Каждый интерфейс и его DTO находятся в `WayCargo.<Owner>.Contracts.V1`; для общих типов обмена используется BuildingBlocks. Адаптеры доступа к БД и Geoapify принадлежат Infrastructure и не попадают в Contracts. Ссылки направлены от составных снимков к простым; Orders вызывает Matching, Matching читает Trips, Trips передаёт типы Routing и Packing, Packing принимает описания Cargo и Fleet. Обратная связь из Application другого модуля ссылается только на Contracts.

## Общие соглашения

Все record в примерах — публичные неизменяемые позиционные DTO v1. Для краткости опущены namespace и using (включая System.Collections.Immutable). ImmutableArray всегда инициализирован; пустой массив означает известное отсутствие элементов. Только тип с ? допускает null. Guid — UUIDv7, версии начинаются с 1. Время DateTimeOffset с нулевым смещением. Имя поля определяет единицу. JSON camelCase, enum — строка с именем значения, все long и decimal на проводе — строки по ТЗ §2. Например, {"massKg":"0.001","volumeM3":"0.000000001","distanceMeters":"9007199254740993","price":{"amount":"18000.00","currency":"RUB"}}. Координаты в GeoJSON — массивы [longitude,latitude]; в бизнес-DTO — именованные свойства. Значения из UI и непривилегированных команд не являются источником subjectId пользователя или разрешений.

~~~csharp
public sealed record Point(double Latitude, double Longitude);
public sealed record Window(DateTimeOffset Start, DateTimeOffset End);
public sealed record SizeMm(int LengthMm, int WidthMm, int HeightMm);
public sealed record Money(decimal Amount, string Currency);
public sealed record Temperature(decimal MinCelsius, decimal MaxCelsius);
public enum ReadMode { Snapshot, ForUpdate }
public enum CargoState { Draft, Published, Assigned, Completed, Cancelled, Expired }
public enum TripState { Draft, Planned, Active, Completed, Cancelled }
public enum ApplicationState { Pending, Approved, Rejected, Withdrawn, Expired, Invalidated }
public enum OrderState { Confirmed, Loaded, InTransit, Delivered, Closed, Cancelled }
public enum StopKind { Start, Pickup, Delivery, Break, Waypoint, End }
public enum StopState { Pending, Arrived, Completed, Skipped }
~~~

CargoState, Orientation, Place, Visit и Piece принадлежат Cargo.Contracts; TripState, StopKind и StopState — Trips.Contracts; ApplicationState и OrderState — Orders.Contracts. LoadOperation, Move, Placement и результаты проверок принадлежат Packing.Contracts. Packing ссылается только на общие значения и входные DTO Cargo/Fleet. Остальные перечисления и записи принадлежат модулю возвращающего их порта. Point, Window, SizeMm, Money, Temperature и ReadMode доступны обеим сторонам как общие типы обмена. Потребитель использует типы владельца без копий DTO.

ReadMode.Snapshot — авторитетное чтение с версией. ForUpdate — блокировка корня до завершения уже открытой транзакции. Технический scope передаётся адаптерам через DI в рамках команды; публичные сигнатуры не передают соединение, DbContext, IQueryable. Вызов ForUpdate/транзакционной записи без общего scope считается ошибкой программирования. Координатор владеет единственными commit и rollback. Внутри транзакции исключены HTTP, расчёт укладки, работа с S3 и публикация в RabbitMQ.

`Task<T?>` для чтения возвращает null для отсутствующего или скрытого объекта. Для прочих ожидаемых отказов адаптер сообщает типизированный ContractFailure с полями Code (string) и ResourceId (Guid?); это общий контракт ошибки исключения. Отмена пробрасывается как OperationCanceledException. Общие коды: Forbidden (403; скрытые объекты → 404), NotFound (404), StaleVersion/StateConflict/TermsChanged/Expired (409), InvalidInput (422), ProviderUnavailable (503), QuotaExceeded (429 с доступным Retry-After). Несовпадение пользовательского If-Match обрабатывает Presentation как 412. Таймаут/ошибка инфраструктуры не превращается в успех или нулевой расчёт. В таблицах ниже приведены дополнительные условия каждого порта.

## A · Identity, Cargo

~~~csharp
public enum BusinessRole { Shipper, Driver, Administrator }
public sealed record ActorSnapshot(Guid Id, long Version, bool Enabled, bool EmailConfirmed,
    ImmutableArray<BusinessRole> Roles);
public interface ICurrentActor { Guid? UserId { get; } }
public interface IActorReader {
    Task<ActorSnapshot?> GetAsync(Guid userId, ReadMode mode, CancellationToken ct);
}

public sealed record PublicUserProfile(string DisplayName);
public interface IPublicProfileReader {
    Task<PublicUserProfile?> GetAsync(Guid userId, CancellationToken ct);
}

public sealed record UserContact(string DisplayName, string? Phone, string? Email = null);
public interface IContactReader {
    Task<UserContact?> GetAsync(Guid userId, CancellationToken ct);
}

public enum Orientation { XYZ, XZY, YXZ, YZX, ZXY, ZYX }
public sealed record Place(Point Location, string DisplayAddress, string TimeZoneId);
public sealed record Visit(Place Place, Window Window, long ServiceSeconds);
public sealed record Piece(Guid Id, string Shape, SizeMm? Size, decimal MassKg, decimal VolumeM3,
    ImmutableArray<Orientation> AllowedOrientations, bool Stackable, decimal? MaxTopMassKg,
    bool UniformMass, Temperature? RequiredTemperature, ImmutableArray<string> Tags,
    ImmutableArray<string> IncompatibleTags, bool ConstraintsKnown);
public sealed record CargoSnapshot(Guid Id, long Version, Guid ShipperId, CargoState State,
    Visit Pickup, Visit Delivery, ImmutableArray<Piece> Pieces, decimal TotalMassKg,
    decimal TotalVolumeM3, Money OfferPrice, DateTimeOffset ExpiresAt);
public interface ICargoReadService {
    Task<CargoSnapshot?> GetAsync(Guid cargoId, ReadMode mode, CancellationToken ct);
    Task<ImmutableArray<CargoSnapshot>> GetPublishedAsync(ImmutableArray<Guid> cargoIds,
        CancellationToken ct);
    Task<ImmutableDictionary<Guid, long>> GetPublishedVersionsAsync(ImmutableArray<Guid> cargoIds,
        CancellationToken ct);
}
public interface ICargoTitleReader {
    Task<ImmutableDictionary<Guid, string>> GetAsync(ImmutableArray<Guid> cargoIds, CancellationToken ct);
}
public interface ICargoAssignmentPort {
    Task AssignAsync(Guid cargoId, long expectedVersion, Guid orderId, CancellationToken ct);
    Task CancelAssignmentAsync(Guid cargoId, long expectedVersion, Guid orderId, CancellationToken ct);
    Task CompleteAsync(Guid cargoId, long expectedVersion, Guid orderId, CancellationToken ct);
}
~~~

Identity определяет UserId из проверенной сессии, null у анонимного запроса/Worker. Для фоновых операций применяются отдельные обработчики с проверкой сохранённого владельца/полномочия. Авторитетные роли/блокировка читаются через IActorReader. Масса и объём Piece относятся к одному физическому месту, Id стабилен во всех расчётах. Cargo разворачивает группы только после проверки лимита. Для кубоида объём рассчитывает backend. UniformMass=true означает заданную в демо однородность, позволяющую брать геометрический центр; иначе модель осей требует отдельно поддерживаемых данных. Пустой RequiredTemperature означает отсутствие температурного требования только при ConstraintsKnown. Снимок для планирования существует после первой публикации (до неё GetAsync возвращает null); опубликованные условия сохраняются для Assigned/Completed/снятого груза. Данные подтверждённых грузов берутся из закреплённых при назначении снимков.

| Порт | Потребитель и режим | Пример и обязательный тест |
|---|---|---|
| ICurrentActor | Presentation и Application всех модулей, без I/O | Подача использует UserId сессии; иной driverId в теле не меняет владельца. null → 401 на защищённом API |
| IActorReader | Orders, Trips, Tracking, Documents; авторизованный сценарий, Snapshot/ForUpdate | Блокировка водителя между расчётом и выбором → Forbidden после повторного чтения; несколько пользователей блокируются в порядке UUID |
| IPublicProfileReader | Cargo после проверки доступа к опубликованному грузу | Содержит только displayName отправителя. Отсутствующий профиль → null |
| IContactReader | Orders и служебные сценарии с отдельной проверкой доступа | В деталях своего заказа участник получает имя второй стороны. Телефон и email доступны в Confirmed, Loaded, InTransit и Delivered. В Closed/Cancelled оба поля равны null. Списки заказов и отклики возвращаются без контактов. Администратор получает имя и телефон обеих сторон в отдельном служебном представлении |
| ICargoTitleReader | Orders; названия грузов для страницы заказов | Отсутствующий груз пропускается в словаре |
| ICargoReadService | Matching и Orders; доверенное внутреннее чтение по заданию/отклику | Оба пакетных метода принимают до 200 уникальных ID и возвращают актуальные Published с действующим сроком. GetPublishedAsync сохраняет порядок входа. GetPublishedVersionsAsync возвращает словарь ID и версий для проверки выдачи Matching. Например, для Published v7 и Assigned v8 словарь содержит только ID опубликованного груза со значением 7 |
| ICargoAssignmentPort | Только координатор Orders в общей транзакции, после проверки участников и версии | Published v7 → Assigned v8 с orderId; отмена до погрузки проверяет тот же orderId, выбирает Published/Expired по часам БД; завершение → Completed. Чужой заказ, повтор с другой версией или гонка → StateConflict/StaleVersion и rollback |

## B · Fleet и Routing

~~~csharp
public sealed record RearDoor(int LeftMm, int BottomMm, int WidthMm, int HeightMm);
public sealed record Support(int Xmm, decimal TareReactionKg, decimal MaxReactionKg);
public sealed record VehicleSpecSnapshot(Guid Id, long Version, Guid DriverId, bool Active,
    string BodyKind, SizeMm? Interior, RearDoor? Door, decimal MaxPayloadKg, decimal MaxGrossKg,
    SizeMm? Exterior, decimal? TareKg, ImmutableArray<Support> Supports,
    Temperature? OperatingRange, ImmutableArray<string> Tags);
public interface IVehicleReadService {
    Task<VehicleSpecSnapshot?> GetAsync(Guid vehicleId, ReadMode mode, CancellationToken ct);
}

public sealed record GeocodeCandidate(Point Point, string Label, string? CountryCode,
    string? Region, string? Kind, double? Confidence, string? TimeZoneId, string? ProviderPlaceId);
public interface IGeocoder {
    Task<ImmutableArray<GeocodeCandidate>> SearchAsync(string text, int limit, CancellationToken ct);
    Task<GeocodeCandidate?> ReverseAsync(Point point, CancellationToken ct);
}
public interface IAddressAutocompleteProvider {
    Task<ImmutableArray<GeocodeCandidate>> SuggestAsync(string text, int limit, CancellationToken ct);
}
public sealed record TruckProfile(SizeMm? Exterior, decimal? GrossKg, string Revision);
public sealed record RouteRequest(ImmutableArray<Point> Stops, TruckProfile Profile);
public sealed record MatrixRequest(ImmutableArray<Point> Sources, ImmutableArray<Point> Targets,
    TruckProfile Profile);
public sealed record Leg(long DistanceMeters, long DrivingSeconds);
public enum Territory { DomesticConfirmed, ForeignDetected, Unknown }
public sealed record RouteResult(ImmutableArray<ImmutableArray<Point>> Lines,
    ImmutableArray<Leg> Legs, Leg Total, Territory Territory, bool? HasFerry, bool? HasToll,
    Money? KnownTollCost, string ProviderRevision, string? Dataset, ImmutableArray<string> Warnings);
public sealed record Cell(int SourceIndex, int TargetIndex, Leg? Estimate);
public interface IRoutingProvider {
    Task<RouteResult> RouteAsync(RouteRequest request, CancellationToken ct);
    Task<ImmutableArray<Cell>> MatrixAsync(MatrixRequest request, CancellationToken ct);
}
~~~

| Порт | Потребитель, доступ и транзакция | Пример и обязательный тест |
|---|---|---|
| IVehicleReadService (Fleet) | Trips, Matching, Orders, Documents для привязки файла машины; чтение внутреннее, caller проверяет driverId. При выборе — ForUpdate | Чужая машина скрыта в HTTP; смена спецификации между расчётом и подтверждением → StaleVersion. Пустые Supports → NeedsManualReview |
| IGeocoder (Routing) | Cargo, Trips и авторизованный UI через Routing; только до блокировок | Запрос по полному адресу → варианты; reverse без совпадения → null. Неверная координата → InvalidInput. Регион и placeId могут отличаться при совпадении точки |
| IAddressAutocompleteProvider (Routing) | Формы Cargo и Trips через API Routing, авторизация/лимит у API, вне транзакции | limit 1–5, короткий ввод даёт POI с Kind или пустой массив; таймаут даёт ProviderUnavailable, отмена прекращает запрос |
| IRoutingProvider (Routing) | Trips/Matching, внутренний грузовой профиль, вне транзакции | A→B и B→A различаются. Для каждой запрошенной пары одна Cell с null при отсутствии данных; лишний/повторный индекс — InvalidProviderResponse (503). Route(A,B,C) возвращает два legs. Непригодный профиль/недостижимость → UnsupportedProfile/NoRoute (422); 429/5xx не подменяют профиль |

RouteResult.Lines сохраняет границы частей MultiLineString и их порядок; на HTTP выдавать GeoJSON с longitude первым. Nullable bool у сведений о пароме/платной дороге означает «поставщик не сообщил». KnownTollCost — сумма для запрошенного маршрута в RUB из доступной оценки. При явном отсутствии платных участков это 0,00 RUB. При отсутствии надёжной суммы — null; если разность сборов по базовому и предложенному маршрутам неизвестна, экономика остаётся неполной. Ограничения размеров, числа точек, Matrix и времени определяются настройками адаптера, превышение → InvalidInput до HTTP.

## B · Packing, Trips

~~~csharp
public enum PackingStatus { Feasible, ProvenInfeasible, NotFoundWithinBudget, NeedsManualReview }
public enum LoadOperation { Pickup, Delivery }
public sealed record Move(Guid StopId, Guid CargoId, Guid PieceId, LoadOperation Kind);
public sealed record Placement(Guid PieceId, int Xmm, int Ymm, int Zmm, Orientation Orientation);
public sealed record PackingInput(VehicleSpecSnapshot Vehicle, ImmutableArray<Piece> Pieces,
    ImmutableArray<Placement> Onboard, ImmutableArray<Move> RemainingMoves);
public sealed record PackingStep(Move Move, Placement Placement);
public sealed record PackingPlan(string AlgorithmVersion, string InputHash,
    ImmutableArray<PackingStep> Steps);
public sealed record PackingResult(PackingStatus Status, PackingPlan? Plan,
    ImmutableArray<string> Reasons);
public sealed record Verification(bool Passed, ImmutableArray<string> Violations);
public interface ILoadFeasibilityStrategy {
    PackingResult Solve(PackingInput input, int maxExpansions, CancellationToken ct);
}
public interface ILoadPlanVerifier {
    Verification Verify(PackingInput input, PackingPlan plan, CancellationToken ct);
}

public sealed record Stop(Guid Id, StopKind Kind, StopState State, Guid? CargoId, Guid? OrderId,
    Visit Visit, DateTimeOffset? ActualAt);
public sealed record TimedStop(Stop Stop, DateTimeOffset Arrival, DateTimeOffset Departure);
public sealed record LegCapacity(Guid FromStopId, Guid ToStopId, decimal RemainingKg,
    decimal RemainingM3);
public sealed record RoutePlanSnapshot(long Version, ImmutableArray<TimedStop> Stops,
    RouteResult Route, ImmutableArray<LegCapacity> Capacity);
public sealed record CostProfile(decimal? LitersPer100Km, decimal? RubPerLiter,
    decimal? OperatingRubPerKm, decimal? DrivingRubPerHour, decimal? ServiceWaitRubPerHour);
public sealed record TripSnapshot(Guid Id, long Version, Guid DriverId, Guid VehicleId,
    TripState State, Point OriginForCalculation, DateTimeOffset StartForCalculation,
    DateTimeOffset LatestEnd, ImmutableArray<Window> Unavailable, long MaxExtraMeters,
    long MaxExtraSeconds, long FrozenHorizonSeconds, CostProfile Costs,
    RoutePlanSnapshot CurrentRoute, PackingPlan? CurrentPacking,
    ImmutableArray<CargoSnapshot> Commitments, ImmutableArray<Placement> Onboard,
    int SearchRadiusMeters = 25_000);
public interface ITripSnapshotReader {
    Task<TripSnapshot?> GetAsync(Guid tripId, ReadMode mode, CancellationToken ct);
    Task<bool> HasCommitmentsAsync(Guid vehicleId, CancellationToken ct);
}
public sealed record TripChange(Guid TripId, long ExpectedVersion, Guid OrderId, Guid CargoId,
    long VehicleVersion, RoutePlanSnapshot NextRoute, PackingPlan NextPacking, string PlanHash);
public interface ITripPlanPort {
    Task ApplyAssignmentAsync(TripChange change, CargoSnapshot assignedCargo, CancellationToken ct);
    Task RemoveAssignmentAsync(TripChange change, CancellationToken ct);
}
public interface ITripOrderLifecyclePort {
    Task CompleteStopAsync(Guid tripId, long expectedVersion, Guid orderId, Guid stopId,
        StopKind kind, DateTimeOffset occurredAt, CancellationToken ct);
}
~~~

Move — одна операция Pickup или Delivery над устойчивым ID места. Полный каталог Pieces включает остаток на борту и будущие погрузки; RemainingMoves упорядочен, включая операции в одной остановке: порядок мест одного груза задаёт LoadingOrder, крупные грузятся первыми, выгрузка идёт в обратном порядке. Placement для выгрузки указывает фактическое размещение снимаемого места. План связывается с каноническим входом (упорядочение полей, единиц, ID и ревизия алгоритма), verifier воспроизводит каждую операцию с Onboard. Feasible несёт Plan, остальные статусы — null и причины. Для пустого остатка допустим пустой проверенный план. TripSnapshot отдаётся для планируемого или активного рейса с рассчитанным CurrentRoute; черновик без плана даёт StateConflict при запросе планирования Matching. Commitments содержит закреплённые версии грузов; Stop связывает заказ, груз и операции, остановки рейса без груза имеют null. Для новой вставки до выбора OrderId равен null, при подтверждении Trips привязывает к заранее сгенерированному OrderId только новые остановки. Trip.Version меняется и при сдвиге оперативной базы, завершении остановки, изменении затрат или спецификации маршрута.

| Порт | Потребитель, доступ и транзакция | Пример и обязательный тест |
|---|---|---|
| ILoadFeasibilityStrategy (Packing) | Matching и перепланирование Trips; чистый вызов вне транзакции, вход проверен владельцем | На одинаковом входе и бюджете идентичные шаги; вес выше предела → ProvenInfeasible, исчерпание поиска → NotFoundWithinBudget; неизвестная опора → NeedsManualReview |
| ILoadPlanVerifier (Packing) | Matching/Trips перед применением плана; чистая независимая проверка без solver | Смещённое место блокирует прямую выгрузку; суммарная масса допустима, перегружена одна опора. Passed=false с конкретной причиной; отмена прекращает воспроизведение |
| ITripSnapshotReader (Trips) | Matching, Orders, Tracking; Documents через доступ заказа; Fleet при изменении машины проверяет HasCommitmentsAsync под блокировкой Fleet (назначение берёт тот же Fleet) | v12 включает загруженное место с прежними координатами; неподходящий владелец → 404 в API. Уже подтверждённая загрузка блокирует изменение машины |
| ITripPlanPort (Trips) | Только координатор Orders после проверки Cargo/Fleet и блокировки Trips; локальная транзакция обязательна | v12 → v13; Apply сохраняет маршрут, укладку и снимок груза. Remove до загрузки сохраняет проверенный остаток и предыдущие обязательства; чужой orderId, неверный planHash, версия/операция → StateConflict/StaleVersion |
| ITripOrderLifecyclePort (Trips) | Orders, только в одной транзакции с переходом заказа; перевозчик из текущего рейса | CompleteStop(Pickup) переносит расчётные места в фактически загруженные; Delivery удаляет их. Выгрузка до погрузки, несовпадающий ID остановки/заказа → StateConflict. При повторе исходной команды по ключу операции не дублируются |

Trips передаёт `SearchRadiusMeters` из версии рейса. В старом снимке отсутствие поля даёт 25 000 м. Matching применяет этот радиус к обеим точкам при предварительном пространственном отборе автоматического задания. Ручной расчёт получает снимок груза по ID через `ICargoReadService.GetAsync`. Оба источника используют общий поиск вставки с проверкой крюка, времени, расписания и укладки. Радиус не входит в `TermsHash`.

## B · Matching и пересчёт плана

~~~csharp
public sealed record Inputs(long CargoVersion, long TripVersion, long VehicleVersion,
    string RoutingRevision, string PackingRevision);
public sealed record Economics(Money KnownExtraCosts, Money? ExtraProfit,
    ImmutableArray<string> MissingCosts);
public sealed record OfferTerms(Guid CargoId, Guid TripId, Guid VehicleId, Guid DriverId,
    Guid ShipperId, Money Price, Window Pickup, Window Delivery, string TermsHash);
public enum RecommendationSource { Automatic, Manual }
public sealed record RecommendationSnapshot(Guid Id, Guid? JobId, DateTimeOffset ValidUntil,
    Inputs Inputs, OfferTerms Terms, RoutePlanSnapshot ProposedRoute, PackingPlan Packing,
    long AdditionalMeters, long AdditionalDrivingSeconds, long AdditionalTotalSeconds,
    Economics Economics, string PlanHash, ImmutableArray<string> Warnings,
    RecommendationSource Source = RecommendationSource.Automatic);
public interface IRecommendationReader {
    Task<RecommendationSnapshot?> GetAsync(Guid recommendationId, Guid driverId, CancellationToken ct);
}
public interface IRecommendationRevalidator {
    Task<RecommendationSnapshot> RecalculateAsync(RecommendationSnapshot submitted,
        CargoSnapshot cargo, TripSnapshot trip, VehicleSpecSnapshot vehicle, CancellationToken ct);
}
public sealed record RemainingPlan(RoutePlanSnapshot Route, PackingPlan Packing, string PlanHash);
public interface ITripReplanner {
    Task<RemainingPlan> WithoutOrderAsync(TripSnapshot trip, VehicleSpecSnapshot vehicle,
        Guid orderId, CancellationToken ct);
}
~~~

Для автоматической рекомендации `JobId` содержит ID задания. В JSON автоматического снимка поле `source` опускается, а при чтении по умолчанию используется `Automatic`. Ручная рекомендация хранит `Source = Manual` и `JobId = null`. Оба источника передают владельца, версионированные входы, условия и план в одном снимке. Orders читает их по обычному `recommendationId` и применяет те же проверки под блокировками при подаче и подтверждении. Источник и ID задания не участвуют в хешах условий и плана.

| Порт | Потребитель, доступ и транзакция | Пример и обязательный тест |
|---|---|---|
| IRecommendationReader (Matching) | Orders при подаче; доверенный driverId по текущему актору, чтение без блокировок | Чужая рекомендация скрыта. По истекшему ValidUntil подача даёт Expired. Сохранённый снимок отклика переживает очистку кеша рекомендаций |
| IRecommendationRevalidator (Matching) | Координатор Orders при выборе отправителем, вне БД-транзакции | На 20-й минуте исходная рекомендация истекла, отклик ещё Pending; пересчёт из submitted и свежих входов допустим. Новый TermsHash → Invalidated. Для укладки порт передаёт точную причину в ContractFailure с кодом ProvenInfeasible, NotFoundWithinBudget или NeedsManualReview (409). Каждый исход блокирует назначение. Исчерпание бюджета само по себе сохраняет Pending до истечения срока. Сбой провайдера → ProviderUnavailable |
| ITripReplanner (Trips) | Orders перед отменой Confirmed, после проверки участника, вне блокировок | Убрать только незагруженный заказ, проверить маршрут/укладку оставшихся грузов. Погруженный груз → StateConflict; если проверенный остаток получить не удалось, все данные сохраняют прежнее состояние |

Версия схемы DTO отделена от версии агрегата, алгоритма и адаптера. Версия маршрута при применении — следующая относительно активного RoutePlanSnapshot. Для TermsHash сериализовать по фиксированной схеме v1 идентификаторы сторон/машины/груза, фиксированную цену, существенные характеристики груза, окна, согласованные ETA, обещанную последовательность остановок, ограничения, дополнительные путь и время, показанную экономику и существенные предупреждения. Для PlanHash включить версии входов, упорядоченные stopId, временную шкалу, геометрию, вместимость, шаги укладки, ревизии расчёта. Поле OrderId у новых точек заполняется после выбора и исключается из обоих хешей этих точек. Повторный расчёт сохраняет идентификаторы новых остановок и мест. Правило канонизации v1 — UTF-8 компактного JSON с фиксированным порядком полей по объявлению DTO, числа по ТЗ §2 (decimal без лишних конечных нулей, кроме Money), UTC с фиксированными 7 знаками дробных секунд, Guid lowercase D, массивы в порядке исполнения, множества сортируются по ordinal. SHA-256 в lowercase hex. В первом PR заморозить общие входные байты и ожидаемые хеши на фикстуре. Для простой демонстрации изменение обещанных ETA или стоимости сравнивается по точному значению на согласованной отображаемой точности (секунды/копейки).

### Предварительный расчёт основного груза R04.1

R05.1.1 добавляет необязательный `PrimaryCargoRequest.SearchSettings` типа `TripSearchSettings` из Trips v1. Поле хранится в расчёте и снимке Pending и участвует в хеше условий при наличии. Отсутствие поля сохраняет прежнюю сериализацию и хеш. `InitialTripAssignment.SearchSettings` передаёт настройки Trips в общей транзакции. При отсутствии значения Trip использует стандартные параметры.

### R05.1.2. Гибкий финиш

Правила для самостоятельно созданного рейса уточнены в разделе R05.1.4.

- `TripInput` и `TripSearchSettings` принимают необязательные `finishMode` (`Fixed`, `Flexible`) и `maxFinishDistanceKm` (целое значение 0–500, по умолчанию 50). При редактировании пропуск сохраняет настройки рейса. Новый расчёт основного груза сохраняет явный эффективный режим, по умолчанию `Flexible`. Исторические снимки без поля имеют прежний хеш и режим `Fixed`.
- `TripSnapshot.FlexibleFinish` передаёт исходный ориентир и лимит, когда разрешён перенос. Исходная точка хранится в `input.stops`, действующая — в последней остановке `plan.stops`. Список рейсов возвращает действующий адрес, для черновика используется входной адрес. PostgreSQL хранит оба значения в существующих снимках JSONB. Архив плана и Outbox сохраняются существующим протоколом.
- Детали и снимок рекомендации содержат `finishChange.previous` и `finishChange.proposed` только для переноса. Они входят в хеш условий при наличии. Хеш плана покрывает координаты, ожидаемое время и геометрию. `searchIncomplete` сообщает, что лимит не позволил сравнить все варианты. Задание поиска после последнего груза возвращает `Partial / VariantBudget`, если такой лимит был исчерпан в любом проходе. Проверенные рекомендации остаются доступны.
- `POST /api/v1/transport-applications` с `recommendationId` и предложенным изменением финиша требует `acceptFinishChange: true`, иначе возвращает `422 InvalidInput`. Признак согласия входит в хеш идемпотентности при значении `true`. Pending хранит согласованную рекомендацию. При подтверждении Orders перепроверяет согласованный вариант до блокировок и действующие версии под блокировками. При изменении существенных условий требуется новый отклик.

`POST /api/v1/primary-cargo-calculations` принимает `PrimaryCargoRequest` и обязательный `Idempotency-Key`. В запрос входят `cargoId`, `vehicleId`, `origin` с координатами WGS84, адресом и часовым поясом IANA либо UTC, `departure`, `latestEnd`, массив `unavailable` и необязательный `costs`. Моменты времени передаются в UTC. Для отсутствующих перерывов передаётся `[]`. Перерывы задаются интервалами недоступности, сортируются по началу и могут соприкасаться. Одна операция движения или обслуживания выполняется целиком в свободном интервале по правилам расписания Trips.

`200 OK` возвращает `PrimaryCargoReceipt` с `id` и `validUntil`. Область ключа — перевозчик и операция расчёта основного груза. Повтор нормализованного запроса возвращает прежний ID после перепроверки, другой запрос под тем же ключом получает `StateConflict`. При параллельном расчёте процесс может вернуть `QuotaExceeded`; после завершения повтор с тем же ключом читает сохранённый результат. PostgreSQL допускает одну запись на пару «перевозчик и ключ».

`GET /api/v1/primary-cargo-calculations/{id}` возвращает владельцу `PrimaryCargoCalculation`. Снимок хранится в Matching с полной геометрией WGS84 в `proposedRoute.route.lines`, расписанием и проверенным `packing`. Развёрнутое расписание содержит Start, Pickup, Delivery и End со стабильными ID остановок. Нулевые участки имеют расстояние и время 0, геометрия такого участка состоит из двух одинаковых точек. Отдельный End совпадает с Delivery по месту, его прибытие и отправление равны окончанию обслуживания Delivery. Версия 1 в `proposedRoute.version` относится к начальному плану. Срок расчёта — минимум из TTL Matching (по умолчанию 900 с) и срока публикации. После выезда расчёт также теряет актуальность. Чтение и повтор через POST используют сохранённую геометрию.

`IPrimaryCargoCalculationReader.GetCurrentAsync(driverId, calculationId, ct)` предназначен для чтения перед подачей. Доверенный вызывающий модуль сначала авторизует действие, затем сохраняет в Pending согласованные `terms`, `request` (включая машину и интервал), `inputs`, идентификатор расчёта, план со стабильными ID для перепроверки и оба хеша. `termsHash` охватывает условия перевозчика, стороны, версию машины, цену, грузовые визиты с рассчитанным временем, общие дорожные метрики, экономику и предупреждения. `planHash` охватывает версии входов, маршрут с расписанием и укладку. Хеши относятся к отдельному сценарию v1.

`IPrimaryCargoRevalidator.RecalculateAsync(submitted, ct)` принимает доверенный снимок Pending, сохраняет ID расчёта и остановок, выполняет проверку версий и пересчитывает расписание, маршрут и укладку вне блокировок. Orders проверяет срок Pending и сравнивает согласованные условия с новыми. Перепроверка сохраняет исходный `validUntil` и использует текущий срок публикации и выезд для проверки возможности выполнения. `ITripAvailabilityReader.GetAsync` проверяет Planned и Active с независимыми признаками занятости машины и водителя для `[Departure, LatestEnd)`.

Доступ проверяется через Identity, Fleet и Documents. Чужой расчёт, чужая машина и черновик груза скрыты за `NotFound`. `Forbidden` означает отсутствие доступа или действующего допуска. `Expired` означает истечение расчёта, публикации или времени выезда. `StaleVersion` означает изменение авторитетного входа. Для занятости используются `VehicleBusy` и `DriverBusy`. Для расписания применяется `NoRoute`, для физической несовместимости — `ProvenInfeasible`, для неизвестных физических условий — `NeedsManualReview`, для исчерпанного бюджета — `NotFoundWithinBudget`. Ошибки провайдера сохраняют коды Routing.

`PrimaryCargoEconomics` использует сверенные суммы участков дороги и длительность от выезда до окончания обслуживания Delivery. `knownCosts` включает известные статьи топлива, эксплуатационных затрат, времени движения, остального времени и платных дорог. `afterKnownCosts` равно цене минус известные расходы. `profit` заполняется при полном наборе статей. Нулевые ставки известны, пропущенные перечислены в `missingCosts`.

### R05.1.4. Обязательная первоначальная остановка

- Trips передаёт `TripSnapshot.OriginalFinish` для самостоятельно созданного рейса. Это снимок исходного `Visit` в виде `Waypoint` с ID рейса, без `cargoId` и `orderId`. Для рейса из основного груза поле отсутствует, в том числе после его отмены. Признак происхождения `PrimaryOrderId` сохраняется в JSON-снимке Trips.
- Matching учитывает точку в матрице, финальной маршрутизации, расписании, стоимости и хешах условий и плана. Новая промежуточная точка остаётся вне списка ID новых грузовых операций. Orders проверяет наличие точки при подаче, а Trips повторяет проверку при записи плана под блокировкой. Обычный API продолжает возвращать `Waypoint` в `plan.stops` и прежний `End` со значениями текущего финиша. Запрос редактирования сохраняет исходный `Visit` в последней остановке `input.stops`.
- При первом переносе Matching переиспользует матричные оценки для исходных координат. При восстановлении точки в историческом рейсе матрица включает исходную точку и два направленных участка между ней и соседними остановками ранее согласованного маршрута. Эти оценки нужны для сравнения с действующим маршрутом. Лимиты финальных вариантов, укладки и квоты провайдера сохраняются.
- Несовместимые рекомендации скрываются из результатов, чтение ручного расчёта и новая подача возвращают `StaleVersion`. При подтверждении несовместимого Pending Orders фиксирует `Invalidated` с причиной `TermsChanged`. Неизменившиеся варианты сохраняют прежний формат хешей. Восстановление точки в историческом рейсе создаёт новую версию плана только при успехе расчёта и транзакции. Схема PostgreSQL остаётся прежней.

### Отклик на основной груз R04.2

`POST /api/v1/transport-applications` принимает `{"recommendationId":"<uuid>"}` для имеющегося рейса или `{"primaryCalculationId":"<uuid>"}` для основного груза. Используется общий `Idempotency-Key`. Два идентификатора, отсутствие идентификаторов и пустой UUID дают `422 InvalidInput`. Для основного отклика `tripId` равен null до подтверждения. Поле `primary` показывает участникам автомобиль, предложенный интервал, запланированное прибытие к погрузке и окончание обслуживания на выгрузке. Полный `PrimaryCargoCalculation` хранится как закрытый неизменяемый снимок Orders. Отклик действует 2 часа по умолчанию, до конца публикации при более раннем истечении. TTL расчёта действует на подаче. Уникальность Pending по паре перевозчик и груз общая, уникальность по рейсу применяется к откликам с рейсом.

При подтверждении Orders перепроверяет доверенный снимок через Matching вне транзакции. Проверяются совпадение существенных условий и стабильность ID остановок и заново вычисляется хеш плана. Временный отказ провайдера и исчерпание бюджета сохраняют Pending. Изменение существенных условий завершает его как Invalidated. Занятость машины или водителя возвращает предметный конфликт и допускает повтор в пределах срока.

Транзакция `READ COMMITTED` резервирует ключ, блокирует участников Identity в порядке UUID, выбранную машину Fleet и Cargo. После этого она читает занятость через Trips, блокирует Pending-отклики груза в порядке UUID, затем проверяет документы, авторитетные версии и сроки по часам PostgreSQL. Orders записывает заказ, Cargo назначает груз, `IInitialTripPort.CreateAsync` создаёт Planned рейс с первым обязательством и привязкой Pickup/Delivery к заказу. Далее Orders утверждает выбранный отклик с реальным `tripId`, закрывает конкурирующие, фиксирует историю, Outbox и результат команды. Повтор с исходным ключом и запросом возвращает созданный заказ. Рейс использует обычные настройки Trips для попутного подбора и сохраняет нулевой участок от Delivery до End.

Миграция Trips `20261213000100_DriverAvailability` перед добавлением ограничения проверяет исторические пересечения Planned/Active по водителю. При конфликте она прерывается с UUID водителя и двух рейсов, сохраняя данные для согласованного исправления. Для диагностики можно выполнить запрос из миграции отдельно. Ограничения GiST по машине и водителю проверяют `[Departure, LatestEnd)` при любой записи Planned/Active. Смежные интервалы разрешены. Проигрыш гонки откатывает заказ, назначение, план, историю и Outbox.

При отмене основного заказа до погрузки Orders использует обычный переход Cancelled. Если обязательство осталось единственным, `IInitialTripPort.CancelAsync` отменяет рейс и освобождает оба интервала без нового запроса маршрута. Иначе существующий `ITripReplanner` рассчитывает план оставшихся грузов до транзакции. Под блокировками сверяется версия рейса и применяется проверенный результат. Cargo, Trips и Orders фиксируют отмену атомарно.

## A · Orders, Documents и права на трекинг

~~~csharp
public sealed record OrderAccessSnapshot(Guid Id, long Version, Guid CargoId, Guid TripId,
    Guid VehicleId, Guid DriverId, Guid ShipperId, OrderState State,
    DateTimeOffset ConfirmedAt, DateTimeOffset? EndedAt);
public interface IOrderReadService {
    Task<OrderAccessSnapshot?> GetAsync(Guid orderId, ReadMode mode, CancellationToken ct);
}
public interface ITripOrderStatusReader {
    Task<bool> HasOutstandingOrdersAsync(Guid tripId, CancellationToken ct);
}
public interface ITrackingAccessPolicy {
    Task<Window?> GetVisibleWindowAsync(Guid orderId, Guid viewerId, CancellationToken ct);
}
public interface IApplicationInvalidationPort {
    Task InvalidateForCargoAsync(Guid cargoId, long newCargoVersion, string reason,
        CancellationToken ct);
}
public interface IOrderDisputePort {
    Task SetOpenDisputeAsync(Guid orderId, long expectedVersion, bool isOpen, CancellationToken ct);
}

public enum DocumentPurpose { DriverLicense, VehicleDocument, DeliveryEvidence, DisputeEvidence }
public enum DocumentState { Pending, Approved, Rejected, Available }
public sealed record DocumentSnapshot(Guid Id, long Version, Guid OwnerId, Guid SubjectId,
    DocumentPurpose Purpose, DocumentState State);
public sealed record DocumentEligibility(Guid DriverDocumentId, long DriverDocumentVersion,
    Guid VehicleDocumentId, long VehicleDocumentVersion);
public interface IDocumentReader {
    Task<DocumentSnapshot?> GetAsync(Guid documentId, ReadMode mode, CancellationToken ct);
    Task<DocumentEligibility?> GetEligibilityAsync(Guid driverId, Guid vehicleId, ReadMode mode,
        CancellationToken ct);
}

public sealed record AdministrativeAction(Guid ActorId, string Operation, Guid ResourceId,
    string Reason, Guid CorrelationId, DateTimeOffset OccurredAt);
public interface IAdministrativeAuditWriter {
    Task AppendAsync(AdministrativeAction action, CancellationToken ct);
}

public enum ReviewRecipientRole { Driver, Shipper }
public sealed record ReputationSummary(long Count, decimal? Average);
public sealed record PublicReview(Guid Id, int Rating, string? Comment, DateTimeOffset CreatedAt);
public sealed record ReviewPosition(DateTimeOffset CreatedAt, Guid Id);
public sealed record ReputationPage(IReadOnlyList<PublicReview> Items, ReviewPosition? Next,
    ReputationSummary Summary);
public interface IShipperReputationReader {
    Task<ReputationSummary> GetSummaryAsync(Guid shipperId, CancellationToken ct);
    Task<ReputationPage> GetPageAsync(Guid shipperId, int limit, ReviewPosition? after, CancellationToken ct);
}
~~~

| Порт | Потребитель, доступ и транзакция | Пример и обязательный тест |
|---|---|---|
| IOrderReadService (Orders) | Tracking, Reviews, Documents, Administration в авторизованном сценарии; Snapshot для чтения, ForUpdate для связанных команд | Сторона получает только свой заказ, для системной политики доверенный caller сверяет ID сторон. Отзыв для Delivered → StateConflict; доказательство другого заказа скрыто |
| ITripOrderStatusReader (Orders) | Trips при досрочном завершении, в общей транзакции под блокировкой строки рейса | Возвращает наличие заказов Confirmed, Loaded или InTransit. Терминальные статусы проверяются вместе с фактическими грузовыми операциями в Trips |
| IShipperReputationReader (Reviews) | Cargo передаёт ID отправителя после проверки активного перевозчика и актуальности опубликованного груза через PostgreSQL. `limit` от 1 до 100, позиция в UTC. Страница и сводка читаются одним SQL-запросом | Для пользователя с двумя ролями среднее по оценкам отправителя 5 и 3 равно 4, независимо от его рейтинга перевозчика. Скрытие исключает отзыв из среднего, количества и страницы. Пустая сводка содержит 0 и null |
| ITrackingAccessPolicy (Orders, A) | Tracking REST и SignalR; актуальное чтение перед подпиской/отправкой, без сетевого провайдера | Возвращает [ConfirmedAt, min(текущее время, предел доступа)] для допущенного участника активного рейса через Trips и Identity. Пустое пересечение, Closed/Cancelled, чужой заказ, отозванные права → null; после повторного подключения закрытый заказ недоступен |
| IApplicationInvalidationPort (Orders) | Cargo при правке, отмене, истечении публикации, в транзакции изменения груза под его блокировкой | Цена v7→v8 — затронутые Pending со старой версией закрываются в порядке UUID, причины/история/Outbox записаны; повтор или запоздалый вызов не закрывает отклик на v8 |
| IOrderDisputePort (Orders) | Administration при открытии и решении обращения в общей транзакции; авторство сверять через OrderAccessSnapshot | Один открытый спор на заказ (условный unique в Administration); изменение флага под заблокированным Order с проверкой версии. Открытие одновременно с автозакрытием даёт одно допустимое состояние; решение сохраняет аудит и снимает блокировку закрытия |
| IDocumentReader (Documents) | Fleet/Trips/Matching/Orders проверяют допуск; Orders и Administration проверяют привязку доказательства. Только серверный сценарий, файл через этот порт не читается | Удостоверение + актуальный документ именно этой машины Approved → пара ID/версий; отсутствие, замена или отказ → null. Чужое доказательство или purpose → отказ. Конкурентная замена сериализуется с выбором по одному субъекту |
| IAdministrativeAuditWriter (Administration) | Identity, Documents, Reviews и Administration записывают аудит после проверки полномочий в общей PostgreSQL-транзакции команды. Момент действия в UTC, correlationId общий с Outbox | Отклонение документа записывает `document.rejected` с ID администратора, ID документа и причиной. Повтор с тем же ключом возвращает сохранённый результат. Ошибка записи или откат команды сохраняет прежнее состояние ресурса |

SubjectId равен driverId для DriverLicense, vehicleId для VehicleDocument, orderId для доказательств. Владелец машины проверяется по Fleet, владелец удостоверения по Identity, участник по Orders. Для каждого проверяемого субъекта существует одна текущая ссылка на документ (unique purpose/subjectId). Загрузка замены, ручное решение и GetEligibilityAsync(ForUpdate) блокируют те же строки субъекта в стабильном порядке; замена повышает версию, прежний файл для очередной проверки не подходит. Отсутствие хотя бы одной строки всегда даёт отказ. Внешние проекции статуса служат только для отображения. Для доказательств состояние Available сразу после валидной записи; ручное подтверждение относится к DriverLicense и VehicleDocument. Личное удостоверение и документ машины не становятся доступны отправителю при назначении.

## Отзывы по закрытому заказу

Reviews определяет автора, получателя и роль получателя по активному подтверждённому аккаунту и снимку Orders. Роль аккаунта должна соответствовать его стороне в заказе. Для записи требуется `Closed`. Состояние терминальное, поэтому берётся снимок заказа внутри транзакции без блокировки его строки. Identity проверяется под блокировкой при каждом вызове, включая идемпотентный повтор. Новая запись с занятым направлением возвращает 409 `StateConflict`. Уникальность пары `(order_id, recipient_role)` обеспечивает PostgreSQL.

Отзывы учитываются по `(recipient_id, recipient_role)` с фильтром видимости. Среднее и количество считаются на сервере, порядок страниц задают `created_at DESC, id DESC`. Видимость отзыва меняется действующей командой модерации с ETag, аудитом и событием `review.moderated.v1`. У автора сохраняется возможность прочитать скрытый отзыв о контрагенте.

Миграция `20261213000100_BilateralReviews` переименовывает столбцы автора и получателя на месте и присваивает прежним строкам роль `Driver`. Она меняет ключ уникальности и обновляет индексы чтения. Обратная миграция завершится ошибкой при наличии отзывов об отправителях, поскольку предыдущая схема допускает только один отзыв на заказ.

## Протокол взаимодействия и контрольная трасса

1. Matching получает груз C версии 7, рейс T версии 12 и машину V версии 3. При успешном verifier и финальном маршруте выпускает рекомендацию R до 10:15 UTC. Отправка R в 10:05 создаёт отклик P до 12:05. На другом рейсе другого перевозчика допускается Q для C. Текущий план T остаётся v12.
2. Отправитель выбирает P в 10:30. Orders восстанавливает снимок из P, вызывает RecalculateAsync и сравнивает согласованные условия. При совпадении открывает транзакцию, блокирует участников, V, C, T, набор откликов C, проверяет актуальные документы. Проверяет срок через clock_timestamp() **после** получения блокировок. Чтение версий и запись новых строк разделены только операциями внутри текущей транзакции. При необходимости добавление новой строки Order с известным уникальным ID не требует захвата ранее существующего Order. Один и тот же порядок используется при подаче/отзыве/истечении, обновлении груза, отмене и открытии спора.
3. Создаёт Order O, AssignAsync(C,7,O), ApplyAssignmentAsync(change,cargo), Approved для P, Invalidated для Q, Outbox и история. Закреплённый CargoSnapshot описывает согласованные характеристики v7; состояние и текущая версия Cargo изменятся в транзакции. T получает v13. Искусственный сбой после любого вызова оставляет Published, оба Pending и T v12. Повтор исходной успешной команды с тем же ключом возвращает O. Проигравший рейс не блокируется и не обновляется.
4. Финализация использует авторитетные права/версии под блокировками без HTTP. Для подтверждённого заказа повтор «загружено» по исходному ключу возвращает записанный результат, другой ключ не позволяет повторно изменить борт. Пропущенная выгрузка препятствует закрытию рейса. При позднем фактическом событии нельзя задним числом перезаписать выполненную остановку.
5. Если при первой проверке выявлено изменение условий или физическая недопустимость, повторно проверить исходные версии и Pending перед записью Invalidated. При гонке читать заново; сбой инфраструктуры допускает повтор. При истечении отклика во время ожидания возвращается Expired с терминальным переходом. TTL рекомендации проверяется только при подаче.

## События и команды v1

Имена ниже — версионированные routing keys. В фигурных скобках перечислены альтернативные действия одного семейства. В каждом payload поля из строки обязательны, кроме явно помеченных ?. Для application.approved.v1 поле orderId обязательно и содержит ID созданного заказа. Тип идентификаторов Guid, время DateTimeOffset, reasonCode — string, версия — long. eventId уникален на факт, correlationId общий для одной команды, causationId указывает породившую команду/событие. envelope.schemaVersion = 1. Внепроцессные payload не включают внутренние снимки с адресами и деталями профиля.

| Производитель → потребители | События и payload | Реакция |
|---|---|---|
| Cargo → Matching, карточки Mongo, Orders/уведомления | cargo.{published,revised,assigned,republished,completed,cancelled,expired}.v1: cargoId, shipperId, state (CargoState), orderId? | Версия в envelope; перечитать авторитетный снимок пачкой или применить tombstone. Повтор/нарушение порядка сохраняет максимальную версию |
| Orders → Notifications, карточки откликов | application.{submitted,approved,rejected,withdrawn,expired,invalidated}.v1: applicationId, cargoId, tripId, driverId, shipperId, state (ApplicationState), expiresAt, orderId?, reasonCode? | Уведомить участников, при выборе закрыть прочие уже в исходной транзакции |
| Orders → Notifications | application.{submitted,rejected,withdrawn,expired,invalidated}.v2: applicationId, cargoId, driverId, shipperId, state, expiresAt, reasonCode? | Состояние основного отклика без рейса. При подтверждении обоих типов публикуется application.approved.v1 с настоящим tripId |
| Orders → Notifications, Tracking, история Mongo, Reviews | order.{confirmed,loaded,in-transit,delivered,closed,cancelled}.v1: orderId, applicationId, cargoId, tripId, driverId, shipperId, state (OrderState), reasonCode? | Обновить карточку/историю, отозвать подписки и повторно проверить доступ |
| Trips → Matching, Tracking | trip.{planned,plan-changed,activated,completed,cancelled}.v1: tripId, vehicleId, driverId, state (TripState), planVersion | Устаревший результат перепроверить, завершение отзывает доступ |
| Trips → Orders | trip.completed.v1: тот же `TripChanged` | Завершить Pending с причиной `TripCompleted`, записать историю и Outbox вместе с отметкой Inbox |
| Trips → Matching | trip.search-radius-changed.v1: тот же `TripChanged` | Новая версия агрегата при прежней версии утверждённого плана |
| Fleet → Matching | vehicle.revised.v1: vehicleId, driverId | Устаревший снимок машины исключить по версии |
| Documents → Notifications, карточки допуска | document.reviewed.v1: documentId, ownerId, subjectId, purpose (DocumentPurpose), state (DocumentState) | Уведомить владельца, показывать актуальное решение |
| Identity → Tracking и доступ | user.suspended.v1: userId | Завершить подписки; каждый защищённый вызов проверяет действующее состояние |
| Administration / Reviews → Notifications, история Mongo для споров | dispute.{opened,resolved}.v1: disputeId, orderId; review.moderated.v1: reviewId, orderId | Участников получить через Orders. Для истории Mongo дочитать версии заказа из Orders |

Matching сравнивает `aggregateVersion` из Fleet и Trips с `Inputs.VehicleVersion` и `Inputs.TripVersion` соответственно. `planVersion` в событии Trips остаётся версией маршрута. Строго более новая версия скрывает устаревшие рекомендации из HTTP-выдачи и завершает устаревшее активное задание с `Failed/StaleVersion`. Равные и более старые версии сохраняют актуальную выдачу. Pending сохраняется до проверки условий в Orders, завершения рейса или других штатных терминальных переходов.

Досрочное завершение проверяет `ITripOrderStatusReader.HasOutstandingOrdersAsync` в общей транзакции под блокировкой корня Trips. Orders читает свои `Confirmed`, `Loaded` и `InTransit` по индексу `ix_orders_outstanding_trip`. Trips проверяет пустой кузов и завершение операций в своём снимке. Подтверждение и GPS под той же блокировкой читают авторитетное состояние в PostgreSQL. `trip.completed.v1` публикуется для обычного и досрочного завершения без изменения схемы события.

Единственная обязательная команда тяжёлого поиска — matching.compute.v1 с jobId, записывается вместе с заданием в Outbox. Повторное получение продолжает работу по lease и курсору. Периодическое истечение откликов и автозакрытие читают ограниченные пачки ID; обработчик заново берёт нужные блокировки. Повторная доставка одного факта сохраняет eventId; новое бизнес-событие получает новый eventId. Контрактные тесты сериализуют одно событие каждого семейства, проверяют повторную доставку, неизвестное дополнительное поле, отсутствие приватных данных и точность чисел.

### Источники проекций MongoDB

- `ICargoCardProjectionSource` отдаёт текущую версию груза по ID и страницы по возрастанию ID. Для состояния Published снимок содержит населённые пункты, окончания окон, срок публикации, массу, объём и цену с валютой. В остальных состояниях снимок отсутствует, а ID и версия образуют tombstone. Просроченная публикация исключается при чтении карточек.
- `GET /api/v1/cargo/{id}/published-details` читает актуальное состояние Cargo в PostgreSQL. Для активного Driver сервер проверяет Published и срок по часам БД, затем берёт имя из Identity. Совпадение ID с записью MongoDB не влияет на доступ.
- `IOrderHistoryProjectionSource` отдаёт текущую версию заказа, страницы переходов одного заказа в заданном интервале версий и страницы по курсору `(orderId, version)`. История содержит состояние и время в UTC. Перед выдачей участнику хост проверяет его доступ через авторитетный сценарий Orders.
- Оба источника читают зафиксированные данные PostgreSQL пачками до 200. Во время перестроения новые изменения продолжает доставлять очередь проекций. Курсор перестроения фиксируется после успешной записи всей пачки.

## R06. Плановое время и расходы

В `TimedStop.timing` сохраняются `serviceStart`, `serviceEnd`, `serviceSeconds`, `windowWaitSeconds` и `slotWaitSeconds`. `waitingSeconds` равен сумме двух видов ожидания. Прибытие и отправление остаются в `arrival` и `departure`, часовой пояс IANA или UTC берётся из `stop.visit.place.timeZoneId`. В HTTP `StopEstimate` часовой пояс находится в `zone`, а фактическая отметка и её состояние передаются в `actualAt` и `state`. Границы операции вычисляются по тому же правилу свободного слота, что и у `TravelTime.SlotEnd`. Моменты передаются в UTC, длительности строками целых секунд. Временные границы приводятся к целым секундам относительно одной точки начала расчёта.

`RoutePlanSnapshot.metrics` содержит пробег в метрах, время, известную плату за платные дороги и точку `from`, с которой рассчитаны показатели. `isRemaining` обозначает расчёт оставшейся части активного плана. В `TripTime` сумма `drivingSeconds`, `waitingSeconds`, `serviceSeconds` и `otherSeconds` равна `totalSeconds`. Явный Break и паузы перед перегоном входят в `otherSeconds`. Ожидание окна и свободного слота обслуживания входят в `waitingSeconds`. Фактические отметки, досрочное завершение и сохранившиеся плановые сведения относятся к своим полям.

Детали рекомендации содержат `time.baseline`, `time.proposed` и `time.change`, список содержит `timeChange`. Каждая дельта равна значению предлагаемого плана минус значение базового. Для Active обе части стартуют из одного оперативного положения в одно время. Расчёт основного груза включает порожний перегон и предоставляет `totalSeconds` и, при наличии, `proposedRoute.metrics`.

В Matching поле `economics.details` и в карточке рейса поле `plannedCosts` используют `TripCosts` с итогом в RUB и пятью статьями в десятичных строках RUB. Топливо равно км × л/100 км × RUB/л ÷ 100, эксплуатация равна км × RUB/км, движение равно секундам движения × RUB/ч ÷ 3600, остальное время равно (всего секунд − секунд движения) × RUB/ч ÷ 3600. Платные дороги учитываются известной платой, при сравнении используется разница двух известных сумм. Подтверждённое отсутствие платных участков даёт ноль. Отсутствие ставки или тарифа даёт `null` в статье, в том числе при нулевой дельте. Денежный итог округляется после сложения до двух знаков по ToEven. Статьи округляются для отображения отдельно. `missingCosts` перечисляет статьи с пропусками, `profit` или `extraProfit` появляется только при полной смете. `afterKnownCosts` в попутном расчёте передаётся при наличии хотя бы одной известной статьи. В основном расчёте сохранено существующее поле `afterKnownCosts`, интерфейс показывает его при наличии известных статей.

Добавочные поля сохраняются в существующих JSONB. Старые снимки читаются без заполнения недостающих статей или расписаний. HTTP-чтение использует снимок без запросов к маршрутизатору. Канонизация v1 по-прежнему включает согласованные времена прибытия и отправления, исходные поля экономики и остальные входы хеша. Производные поля расчёта исключены. Повторная проверка попутного отклика без `time` использует прежние правила для секунд движения из итога провайдера и разницы времён финиша. В новых попутных расчётах секунды движения суммируются по перегонам расписания.

## Набор проверок для первого PR

A и B фиксируют общие JSON-векторы и проверяют каждый порт по таблицам сначала на двойнике, затем на реализации владельца. Тест с двумя независимыми соединениями PostgreSQL покрывает одновременное подтверждение, смену цены, истечение под блокировкой, отзыв, замену документа, задержку проекции и откат после записи Trips. Проверка ссылок между сборками запрещает доступ к чужим Domain/Infrastructure. Снимки пересобираются из зафиксированных данных даже после удаления Redis. Для S3 нужен отдельный тест через настоящий приватный бакет: владелец и администратор получают временную ссылку, посторонний получает отказ, ссылка по истечении срока перестаёт работать.
