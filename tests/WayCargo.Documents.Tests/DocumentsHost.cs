using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Npgsql;

using WayCargo.Administration.Infrastructure;
using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Documents.Application;
using WayCargo.Documents.Infrastructure;
using WayCargo.Documents.Presentation;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Orders.Contracts.V1;
using WayCargo.TestKit;

namespace WayCargo.Documents.Tests;

public sealed class DocumentsDatabase : IAsyncLifetime
{
    public TestDatabase Database { get; } = new();

    public async Task InitializeAsync()
    {
        await Database.InitializeAsync();
        if (Database.Available)
        {
            await Database.MigrateAsync(source => new DocumentsDbContext(
                TestDatabase.Configure<DocumentsDbContext>(source, DocumentsDbContext.Configure)));
            await Database.MigrateAsync(source => new AdministrationDbContext(
                TestDatabase.Configure<AdministrationDbContext>(source, AdministrationDbContext.Configure)));
        }
    }

    public Task DisposeAsync() => Database.DisposeAsync();
}

internal sealed class MemoryObjects : IDocumentObjectStore
{
    public ConcurrentDictionary<string, byte[]> Objects { get; } = new();
    public int Puts;
    public bool FailPut { get; set; }

    public Task PutAsync(string objectKey, ReadOnlyMemory<byte> content, string mediaType, CancellationToken ct)
    {
        if (FailPut)
        {
            throw new HttpRequestException("The object store is down.");
        }

        Interlocked.Increment(ref Puts);
        Objects[objectKey] = content.ToArray();
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string objectKey, CancellationToken ct)
    {
        Objects.TryRemove(objectKey, out _);
        return Task.CompletedTask;
    }

    public Task<Uri> CreateDownloadUrlAsync(string objectKey, string fileName, DateTimeOffset expiresAt,
        CancellationToken ct) => Task.FromResult(new Uri($"https://objects.test/{objectKey}?name={fileName}"));
}

// Fleet, Identity and Orders stand-ins with the owners and parties the tests set up.
internal sealed class Vehicles : IVehicleReadService
{
    public ConcurrentDictionary<Guid, VehicleSpecSnapshot> Items { get; } = new();

    public Guid Add(Guid driverId)
    {
        var id = Guid.CreateVersion7();
        Items[id] = new(id, 1, driverId, true, "Фургон", null, null, 1000m, 3500m, null, null, [], null, []);
        return id;
    }

    public Task<VehicleSpecSnapshot?> GetAsync(Guid vehicleId, ReadMode mode, CancellationToken ct) =>
        Task.FromResult(Items.GetValueOrDefault(vehicleId));
}

internal sealed class Contacts : IContactReader
{
    public Task<UserContact?> GetAsync(Guid userId, CancellationToken ct) =>
        Task.FromResult<UserContact?>(new($"Водитель {userId:N}", "+70000000000"));
}

internal sealed class Orders : IOrderReadService
{
    public ConcurrentDictionary<Guid, OrderAccessSnapshot> Items { get; } = new();
    public int FailAfterCalls { get; set; } = int.MaxValue;
    private int _calls;

    public Guid Add(Guid driverId, Guid shipperId)
    {
        var id = Guid.CreateVersion7();
        Items[id] = new(id, 1, Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), driverId,
            shipperId, OrderState.Confirmed, DateTimeOffset.UtcNow, null);
        return id;
    }

    public Task<OrderAccessSnapshot?> GetAsync(Guid orderId, ReadMode mode, CancellationToken ct) =>
        Interlocked.Increment(ref _calls) > FailAfterCalls
            ? throw new TimeoutException("Orders did not answer.")
            : Task.FromResult(Items.GetValueOrDefault(orderId));
}

internal sealed class DocumentsHost : IAsyncDisposable
{
    public static readonly byte[] Pdf = [.. "%PDF-1.7\n% синтетический документ\n"u8, .. new byte[200]];
    public static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. new byte[100]];
    public static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, .. new byte[100]];

    private DocumentsHost(WebApplication app, TestActors actors, MemoryObjects objects, Vehicles vehicles, Orders orders)
    {
        App = app;
        Actors = actors;
        Objects = objects;
        Vehicles = vehicles;
        Orders = orders;
        Client = new HttpClient { BaseAddress = new(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(60) };
    }

    public WebApplication App { get; }
    public HttpClient Client { get; }
    public TestActors Actors { get; }
    public MemoryObjects Objects { get; }
    public Vehicles Vehicles { get; }
    public Orders Orders { get; }

    public static async Task<DocumentsHost> StartAsync(TestDatabase database, IDocumentObjectStore? store = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        TestActors actors = new();
        MemoryObjects objects = new();
        Vehicles vehicles = new();
        Orders orders = new();
        builder.Services.AddSingleton<NpgsqlDataSource>(_ => NpgsqlDataSource.Create(database.ConnectionString));
        builder.Services.ConfigureHttpJsonOptions(options => WireJson.Configure(options.SerializerOptions));
        builder.Services.AddTestIdentity(actors);
        builder.Services.AddSingleton(store ?? objects);
        if (store is not null)
        {
            builder.Configuration["Documents:DownloadUrlLifetime"] = "00:00:08";
        }
        builder.Services.AddSingleton<IVehicleReadService>(vehicles);
        builder.Services.AddSingleton<IContactReader, Contacts>();
        builder.Services.AddSingleton<IOrderReadService>(orders);
        builder.Services.AddDocumentsModule(builder.Configuration);
        builder.Services.AddAdministrationModule();
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapDocuments();
        await app.StartAsync();
        return new(app, actors, objects, vehicles, orders);
    }

    public async Task<HttpResponseMessage> UploadAsync(Guid? user, string purpose, Guid subjectId, byte[] content,
        string fileName = "doc.pdf", string mediaType = "application/pdf", string? key = null)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(purpose), "purpose");
        form.Add(new StringContent(subjectId.ToString()), "subjectId");
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        form.Add(file, "file", fileName);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/documents") { Content = form };
        Identify(request, user);
        request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        return await Client.SendAsync(request);
    }

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, Guid? user, string? json = null,
        string? key = null, string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (json is not null)
        {
            request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        }

        Identify(request, user);
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return await Client.SendAsync(request);
    }

    public async Task<JsonElement> UploadedAsync(Guid user, string purpose, Guid subjectId, byte[]? content = null)
    {
        content ??= Pdf;
        var (name, media) = content[0] switch
        {
            0xFF => ("photo.jpg", "image/jpeg"),
            0x89 => ("scan.png", "image/png"),
            _ => ("doc.pdf", "application/pdf")
        };
        using var response = await UploadAsync(user, purpose, subjectId, content, name, media);
        return await ReadAsync(response, HttpStatusCode.Created);
    }

    public async Task<JsonElement> DecideAsync(Guid admin, JsonElement document, bool approve, string? reason = null)
    {
        using var response = await SendAsync(HttpMethod.Post,
            $"/api/v1/admin/documents/{document.GetProperty("id").GetGuid()}/{(approve ? "approve" : "reject")}", admin,
            approve ? null : JsonSerializer.Serialize(new { reason }), Guid.NewGuid().ToString(),
            $"\"{document.GetProperty("version").GetString()}\"");
        return await ReadAsync(response, HttpStatusCode.OK);
    }

    public async Task<T> InTransactionAsync<T>(Func<IServiceProvider, CancellationToken, Task<T>> work)
    {
        await using var scope = App.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<BuildingBlocks.Persistence.Postgres.PostgresUnitOfWork>()
            .ExecuteAsync(ct => work(scope.ServiceProvider, ct), CancellationToken.None);
    }

    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{response.StatusCode}: {body}");
        using var json = JsonDocument.Parse(body);
        return json.RootElement.Clone();
    }

    public static async Task ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code,
        string? field = null)
    {
        var problem = await ReadAsync(response, status);
        Assert.Equal(code, problem.GetProperty("code").GetString());
        if (field is not null)
        {
            Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), problem.ToString());
        }
    }

    private static void Identify(HttpRequestMessage request, Guid? user)
    {
        if (user is { } id)
        {
            request.Headers.Add(TestAuthentication.Header, id.ToString());
        }
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await App.StopAsync();
        await App.DisposeAsync();
    }
}
