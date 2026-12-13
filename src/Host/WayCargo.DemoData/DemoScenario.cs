using System.Collections.Immutable;
using System.Text.Json;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Cargo.Domain;
using WayCargo.Cargo.Infrastructure;
using WayCargo.Cargo.Presentation;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Presentation;
using WayCargo.Tracking.Application;
using WayCargo.Trips.Contracts.V1;
using WayCargo.Trips.Domain;

namespace WayCargo.DemoData;

internal sealed class DemoScenario(DemoClient client, DemoProgress progress, string domain, DateTimeOffset startedAt)
{
    private sealed record City(string Name, string Address, double Latitude, double Longitude);

    private static readonly City Moscow = new("Москва", "Москва, Демонстрационная улица, 1", 55.7558, 37.6173);
    private static readonly City Vladimir = new("Владимир", "Владимир, Демонстрационная улица, 2", 56.1290, 40.4066);
    private static readonly City NizhnyNovgorod = new("Нижний Новгород", "Нижний Новгород, Демонстрационная улица, 3", 56.3269, 44.0059);
    private static readonly City Cheboksary = new("Чебоксары", "Чебоксары, Демонстрационная улица, 4", 56.1322, 47.2519);
    private static readonly City Kazan = new("Казань", "Казань, Демонстрационная улица, 5", 55.7961, 49.1064);
    private static readonly City Tver = new("Тверь", "Тверь, Демонстрационная улица, 6", 56.8587, 35.9176);
    private static readonly City Volochyok = new("Вышний Волочёк", "Вышний Волочёк, Демонстрационная улица, 7", 57.5913, 34.5645);
    private static readonly City Petersburg = new("Санкт-Петербург", "Санкт-Петербург, Демонстрационная улица, 8", 59.9343, 30.3351);
    private static readonly City Tula = new("Тула", "Тула, Демонстрационная улица, 9", 54.1931, 37.6173);
    private static readonly City Yelets = new("Елец", "Елец, Демонстрационная улица, 10", 52.6237, 38.5017);
    private static readonly City Voronezh = new("Воронеж", "Воронеж, Демонстрационная улица, 11", 51.6608, 39.2003);

    // 6.2 x 2.4 x 2.4 m, 5 t. Field names follow the vehicle form of the web application.
    private const string Truck = """
        {"bodyKind":"Box","interior":{"lengthMm":6200,"widthMm":2400,"heightMm":2400},
         "door":{"leftMm":0,"bottomMm":0,"widthMm":2400,"heightMm":2300},
         "maxPayloadKg":"5000","maxGrossKg":"12000","tareKg":"7000",
         "exterior":{"lengthMm":8500,"widthMm":2500,"heightMm":3600},
         "supports":[{"xmm":-1000,"tareReactionKg":"3500","maxReactionKg":"6500"},
                     {"xmm":4800,"tareReactionKg":"3500","maxReactionKg":"9000"}],"operatingRange":null,"tags":[]}
        """;

    // 4 x 2 x 2 m, 1 t.
    private const string Van = """
        {"bodyKind":"Box","interior":{"lengthMm":4000,"widthMm":2000,"heightMm":2000},
         "door":{"leftMm":0,"bottomMm":0,"widthMm":2000,"heightMm":1900},
         "maxPayloadKg":"1000","maxGrossKg":"3500","tareKg":"2500",
         "exterior":{"lengthMm":6000,"widthMm":2200,"heightMm":2700},
         "supports":[{"xmm":-300,"tareReactionKg":"1300","maxReactionKg":"2000"},
                     {"xmm":4000,"tareReactionKg":"1200","maxReactionKg":"2100"}],"operatingRange":null,"tags":[]}
        """;

    // Whole seconds keep the windows identical after every serialization.
    private readonly DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(startedAt.ToUnixTimeSeconds()).AddMinutes(-5);

    internal async Task<IReadOnlyList<DemoAccount>> RunAsync(Func<string, string, Task<string>> provisionAdministrator,
        CancellationToken ct)
    {
        progress.Report("Creating accounts...");
        var ivan = await client.RegisterAsync($"ivan@{domain}", "Иван Соколов", "+70000000001", [BusinessRole.Driver], ct);
        var marina = await client.RegisterAsync($"marina@{domain}", "Марина Орлова", "+70000000002", [BusinessRole.Driver], ct);
        var petr = await client.RegisterAsync($"petr@{domain}", "Пётр Лебедев", "+70000000003", [BusinessRole.Driver], ct);
        var olga = await client.RegisterAsync($"olga@{domain}", "Ольга Белова", "+70000000004", [BusinessRole.Shipper], ct);
        var dmitry = await client.RegisterAsync($"dmitry@{domain}", "Дмитрий Фомин", "+70000000005", [BusinessRole.Shipper], ct);
        string administratorEmail = $"admin@{domain}";
        string authenticatorKey = await provisionAdministrator(administratorEmail, "Демо Администратор");
        var administrator = await client.SignInAsync(administratorEmail, authenticatorKey, ct);

        progress.Report("Creating vehicles and reviewing documents...");
        var ivanTruck = await AddVehicleAsync(ivan, Truck, ct);
        var ivanVan = await AddVehicleAsync(ivan, Van, ct);
        var marinaTruck = await AddVehicleAsync(marina, Truck, ct);
        await ApproveAsync(ivan, administrator, "DriverLicense", ivan.Id, ct);
        await ApproveAsync(ivan, administrator, "VehicleDocument", ivanTruck, ct);
        await ApproveAsync(ivan, administrator, "VehicleDocument", ivanVan, ct);
        await ApproveAsync(marina, administrator, "DriverLicense", marina.Id, ct);
        await ApproveAsync(marina, administrator, "VehicleDocument", marinaTruck, ct);

        // Petr waits for the administrator: two documents stay in the review queue.
        var petrVan = await AddVehicleAsync(petr, Van, ct);
        await client.UploadAsync(petr, "DriverLicense", petr.Id, ct);
        await client.UploadAsync(petr, "VehicleDocument", petrVan, ct);

        progress.Report("Completing past orders...");
        var tomorrow = now.AddDays(1);
        var finished = await DeliverAsync(ivan, ivanVan, olga, Moscow, Tver, Moscow, Tver,
            Load("Образцы тканей", 6, 35, new(800, 600, 500), 14_500), ct);
        await CloseAsync(finished, olga, 5, "Всё привезли вовремя, упаковка целая.", ct);
        await FinishTripAsync(ivan, finished.TripId, ct);

        var second = await DeliverAsync(marina, marinaTruck, dmitry, Tula, Voronezh, Tula, Yelets,
            Load("Садовый инвентарь", 3, 260, new(1200, 800, 1100), 21_000), ct);
        await CloseAsync(second, dmitry, 4, "Доставили аккуратно, но с небольшим опозданием.", ct);
        await FinishTripAsync(marina, second.TripId, ct);

        progress.Report("Opening a dispute...");
        var disputed = await DeliverAsync(marina, marinaTruck, olga, Tula, Voronezh, Tula, Voronezh,
            Load("Керамическая плитка", 2, 750, new(1200, 800, 700), 32_000), ct);
        var evidence = await client.UploadAsync(olga, "DisputeEvidence", disputed.OrderId, ct);
        await client.SendAsync(olga, HttpMethod.Post, $"/orders/{disputed.OrderId}/disputes",
            new { reason = "Часть упаковок повреждена, прошу разобраться.", evidenceIds = new[] { evidence } }, disputed.Version, ct);
        await FinishTripAsync(marina, disputed.TripId, ct);

        progress.Report("Sending a vehicle on the road...");
        var roadWindow = TripWindow(now);
        var road = await PlanTripAsync(ivan, ivanTruck, [Moscow, Vladimir, NizhnyNovgorod, Cheboksary, Kazan], roadWindow, ct);
        var moving = await ConfirmAsync(ivan, road, olga, Moscow, NizhnyNovgorod, now,
            Load("Мебель в упаковке", 3, 240, new(1800, 800, 1500), 48_000), ct);
        var stops = await ActivateAsync(ivan, road, ct);
        moving = await LoadAsync(ivan, moving, stops, ct);
        await SendPositionsAsync(ivan, road, Moscow, NizhnyNovgorod, ct);

        progress.Report("Planning the next trips and offers...");
        var northWindow = TripWindow(roadWindow.End);
        var north = await PlanTripAsync(ivan, ivanVan, [Moscow, Tver, Volochyok, Petersburg], northWindow, ct);
        await ConfirmAsync(ivan, north, dmitry, Tver, Volochyok, northWindow.Start,
            Load("Офисная техника", 8, 30, new(800, 600, 600), 26_500), ct);
        var northTwo = await PlanTripAsync(marina, marinaTruck, [Moscow, Tver, Petersburg], northWindow, ct);

        // Two carriers compete for one load, the shipper has not chosen yet.
        var contested = await PublishAsync(olga, Moscow, Petersburg, northWindow.Start,
            Load("Книги для библиотек", 24, 15, new(600, 400, 400), 29_900), ct);
        await ApplyAsync(ivan, north, contested, ct);
        await ApplyAsync(marina, northTwo, contested, ct);

        progress.Report("Filling the catalog...");
        await PublishAsync(olga, Vladimir, Kazan, now, Load("Кабель на паллетах", 2, 420, new(1200, 800, 900), 31_000), ct);
        await PublishAsync(dmitry, NizhnyNovgorod, Cheboksary, now, Load("Бытовая химия", 24, 20, new(600, 400, 400), 12_800), ct);
        await PublishAsync(dmitry, Tver, Petersburg, northWindow.Start, Load("Посуда", 16, 18, new(600, 400, 400), 18_400), ct);
        await PublishAsync(olga, Tula, Voronezh, tomorrow.AddDays(1), Load("Строительные смеси", 2, 900, new(1200, 800, 900), 27_500), ct);
        await PublishAsync(dmitry, Moscow, Kazan, tomorrow.AddDays(2), Load("Запчасти", 2, 380, new(1200, 800, 1100), 39_000), ct);
        await CreateDraftAsync(olga, Moscow, Vladimir, tomorrow.AddDays(3), Load("Выставочные стенды", 2, 140, new(2000, 800, 1200), 15_000), ct);

        return
        [
            new(ivan.Email, "carrier with an active trip, a planned trip and reviews"),
            new(marina.Email, "carrier with an open dispute and a pending offer"),
            new(petr.Email, "carrier waiting for document review"),
            new(olga.Email, "shipper with orders, offers to choose from and a draft"),
            new(dmitry.Email, "shipper with a confirmed order and published cargo"),
            new(administratorEmail, "administrator, signs in with a one-time code", authenticatorKey)
        ];
    }

    private sealed record Goods(string Title, CargoGroupForm Group, Money Price);

    private sealed record DemoOrder(Guid OrderId, Guid TripId, string Version);

    private static Goods Load(string title, int quantity, decimal massKg, SizeMm size, decimal price) =>
        new(title, new(quantity, CargoGroup.Cuboid, massKg, [Orientation.XYZ, Orientation.YXZ], Stackable: true,
            UniformMass: true, ConstraintsKnown: true, [], [], Size: size, MaxTopMassKg: massKg * 2), new(price, "RUB"));

    private static Place PlaceOf(City city) => new(new(city.Latitude, city.Longitude), city.Address, "Europe/Moscow");

    private async Task<Guid> AddVehicleAsync(DemoUser driver, string specification, CancellationToken ct) =>
        (await client.SendAsync(driver, HttpMethod.Post, "/vehicles",
            JsonSerializer.Deserialize<JsonElement>(specification), ct: ct)).Id;

    private async Task ApproveAsync(DemoUser driver, DemoUser administrator, string purpose, Guid subject, CancellationToken ct)
    {
        var document = await client.UploadAsync(driver, purpose, subject, ct);
        await client.SendAsync(administrator, HttpMethod.Post, $"/admin/documents/{document}/approve", version: "\"1\"", ct: ct);
    }

    private async Task<Guid> CreateDraftAsync(DemoUser shipper, City from, City to, DateTimeOffset ready, Goods goods,
        CancellationToken ct)
    {
        var form = new CargoForm(goods.Title,
            new(PlaceOf(from), from.Name, new(ready, ready.AddHours(14)), 900),
            new(PlaceOf(to), to.Name, new(ready.AddHours(1), ready.AddHours(30)), 900), [goods.Group], goods.Price,
            "Демонстрационный груз.");
        return (await client.SendAsync(shipper, HttpMethod.Post, "/cargo", form, ct: ct)).Id;
    }

    private async Task<Guid> PublishAsync(DemoUser shipper, City from, City to, DateTimeOffset ready, Goods goods,
        CancellationToken ct)
    {
        var id = await CreateDraftAsync(shipper, from, to, ready, goods, ct);
        await client.SendAsync(shipper, HttpMethod.Post, $"/cargo/{id}/publish", version: "\"1\"", ct: ct);
        return id;
    }

    private static Window TripWindow(DateTimeOffset departure) => new(departure, departure.AddHours(36));

    private async Task<Guid> PlanTripAsync(DemoUser driver, Guid vehicle, City[] cities, Window window,
        CancellationToken ct)
    {
        var input = new TripInput(vehicle, window.Start, window.End,
            [.. cities.Select((city, index) => new StopInput(null, index == 0 ? StopKind.Start
                : index == cities.Length - 1 ? StopKind.End : StopKind.Waypoint, new(PlaceOf(city), window, 0)))],
            [], MaxExtraMeters: 300_000, MaxExtraSeconds: 28_800, FrozenHorizonSeconds: 0,
            Costs: new(18m, 65m, 6m, 350m, 200m));
        var trip = await client.SendAsync(driver, HttpMethod.Post, "/trips", input, ct: ct);
        await client.SendAsync(driver, HttpMethod.Post, $"/trips/{trip.Id}/plan", version: trip.Version, ct: ct);
        return trip.Id;
    }

    // Runs the same background calculation a carrier starts with "Подобрать груз".
    private async Task<Guid> ApplyAsync(DemoUser driver, Guid trip, Guid cargo, CancellationToken ct)
    {
        await progress.WaitForCandidateAsync(cargo, ct);
        var job = await client.SendAsync(driver, HttpMethod.Post, $"/trips/{trip}/matching-jobs", ct: ct);
        await DemoProgress.WaitAsync("the Matching calculation", async token =>
        {
            var state = (await client.SendAsync(driver, HttpMethod.Get, $"/matching-jobs/{job.Id}", ct: token))
                .Body.GetProperty("state").GetString();
            return state is "Queued" or "Running" ? false
                : state == "Completed" ? true : throw new DemoDataException($"The Matching calculation ended as {state}.");
        }, ct);
        var page = await client.SendAsync(driver, HttpMethod.Get, $"/matching-jobs/{job.Id}/recommendations", ct: ct);
        var found = page.Body.GetProperty("items").EnumerateArray()
            .FirstOrDefault(item => item.GetProperty("cargoId").GetGuid() == cargo);
        if (found.ValueKind == JsonValueKind.Undefined)
            throw new DemoDataException("Matching did not suggest the demo cargo for its trip.");
        return (await client.SendAsync(driver, HttpMethod.Post, "/transport-applications",
            new { recommendationId = found.GetProperty("id").GetGuid() }, ct: ct)).Id;
    }

    private async Task<DemoOrder> ConfirmAsync(DemoUser driver, Guid trip, DemoUser shipper, City from, City to,
        DateTimeOffset ready, Goods goods, CancellationToken ct)
    {
        var cargo = await PublishAsync(shipper, from, to, ready, goods, ct);
        var application = await ApplyAsync(driver, trip, cargo, ct);
        var order = await client.SendAsync(shipper, HttpMethod.Post, $"/transport-applications/{application}/approve",
            version: "\"1\"", ct: ct);
        return new(order.Id, trip, "\"1\"");
    }

    private async Task<Stop[]> ActivateAsync(DemoUser driver, Guid trip, CancellationToken ct)
    {
        var planned = await client.SendAsync(driver, HttpMethod.Get, $"/trips/{trip}", ct: ct);
        var active = await client.SendAsync(driver, HttpMethod.Post, $"/trips/{trip}/activate", version: planned.Version, ct: ct);
        var stops = active.Body.Deserialize<Trip>(WireJson.Options)!.Plan!.Stops.Select(item => item.Stop).ToArray();
        await client.SendAsync(driver, HttpMethod.Post, $"/trips/{trip}/stops/{stops[0].Id}/complete", version: active.Version, ct: ct);
        return stops;
    }

    private async Task<DemoOrder> LoadAsync(DemoUser driver, DemoOrder order, Stop[] stops, CancellationToken ct)
    {
        var pickup = stops.Single(stop => stop.Kind == StopKind.Pickup).Id;
        var loaded = await client.SendAsync(driver, HttpMethod.Post, $"/orders/{order.OrderId}/loaded",
            new OrderStopRequest(pickup), order.Version, ct);
        var transit = await client.SendAsync(driver, HttpMethod.Post, $"/orders/{order.OrderId}/in-transit",
            version: loaded.Version, ct: ct);
        return order with { Version = transit.Version! };
    }

    private async Task<DemoOrder> DeliverAsync(DemoUser driver, Guid vehicle, DemoUser shipper, City start, City finish,
        City pickup, City delivery, Goods goods, CancellationToken ct)
    {
        var trip = await PlanTripAsync(driver, vehicle, [start, finish], TripWindow(now), ct);
        var order = await ConfirmAsync(driver, trip, shipper, pickup, delivery, now, goods, ct);
        var stops = await ActivateAsync(driver, trip, ct);
        order = await LoadAsync(driver, order, stops, ct);
        var evidence = await client.UploadAsync(driver, "DeliveryEvidence", order.OrderId, ct);
        var dropoff = stops.Single(stop => stop.Kind == StopKind.Delivery).Id;
        var delivered = await client.SendAsync(driver, HttpMethod.Post, $"/orders/{order.OrderId}/delivered",
            new OrderStopRequest(dropoff, evidence), order.Version, ct);
        return order with { Version = delivered.Version! };
    }

    private async Task CloseAsync(DemoOrder order, DemoUser shipper, int rating, string comment, CancellationToken ct)
    {
        await client.SendAsync(shipper, HttpMethod.Post, $"/orders/{order.OrderId}/close", version: order.Version, ct: ct);
        await client.SendAsync(shipper, HttpMethod.Post, $"/orders/{order.OrderId}/review", new { rating, comment }, ct: ct);
    }

    // Completing the trip after its last stop frees the vehicle.
    private async Task FinishTripAsync(DemoUser driver, Guid trip, CancellationToken ct)
    {
        var current = await client.SendAsync(driver, HttpMethod.Get, $"/trips/{trip}", ct: ct);
        var last = current.Body.Deserialize<Trip>(WireJson.Options)!.Plan!.Stops[^1].Stop.Id;
        var arrived = await client.SendAsync(driver, HttpMethod.Post, $"/trips/{trip}/stops/{last}/complete",
            version: current.Version, ct: ct);
        await client.SendAsync(driver, HttpMethod.Post, $"/trips/{trip}/finish", version: arrived.Version, ct: ct);
    }

    private async Task SendPositionsAsync(DemoUser driver, Guid trip, City from, City to, CancellationToken ct)
    {
        const int count = 10;
        var latest = DateTimeOffset.UtcNow;
        var samples = Enumerable.Range(1, count).Select(index =>
        {
            // The first kilometres after loading, one position every 20 seconds.
            double share = 0.002 * index;
            return new GpsSample(Guid.NewGuid(), latest.AddSeconds(20 * (index - count)),
                from.Latitude + (to.Latitude - from.Latitude) * share,
                from.Longitude + (to.Longitude - from.Longitude) * share, 8, 19, 78);
        }).ToArray();
        await client.SendAsync(driver, HttpMethod.Post, $"/trips/{trip}/gps/batches", new GpsBatch(samples), ct: ct);
    }
}
