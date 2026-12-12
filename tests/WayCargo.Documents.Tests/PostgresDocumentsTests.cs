using System.Net;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using WayCargo.BuildingBlocks.Application;
using WayCargo.Documents.Application;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Documents.Infrastructure;
using WayCargo.Identity.Contracts.V1;
using WayCargo.TestKit;

namespace WayCargo.Documents.Tests;

public sealed class PostgresDocumentsTests(DocumentsDatabase fixture) : IClassFixture<DocumentsDatabase>
{
    private TestDatabase Database => fixture.Database;

    [PostgresFact]
    public async Task UploadStoresOneObjectAndReplaysTheSameAttempt()
    {
        await using var host = await DocumentsHost.StartAsync(Database);
        var driver = host.Actors.Add(BusinessRole.Driver);
        string key = Guid.NewGuid().ToString();

        using var uploaded = await host.UploadAsync(driver, "DriverLicense", driver, DocumentsHost.Pdf, key: key);
        var document = await DocumentsHost.ReadAsync(uploaded, HttpStatusCode.Created);
        var id = document.GetProperty("id").GetGuid();
        Assert.Equal($"/api/v1/documents/{id}", uploaded.Headers.Location?.OriginalString);
        Assert.Equal("\"1\"", uploaded.Headers.ETag?.Tag);
        Assert.Equal("Pending", document.GetProperty("state").GetString());
        Assert.Equal("DriverLicense", document.GetProperty("purpose").GetString());
        Assert.Equal(driver, document.GetProperty("subjectId").GetGuid());
        Assert.Equal("Pdf", document.GetProperty("format").GetString());
        Assert.Equal(DocumentsHost.Pdf.Length, document.GetProperty("sizeBytes").GetInt32());

        using var replay = await host.UploadAsync(driver, "DriverLicense", driver, DocumentsHost.Pdf, key: key);
        Assert.Equal(id, (await DocumentsHost.ReadAsync(replay, HttpStatusCode.Created)).GetProperty("id").GetGuid());
        using var other = await host.UploadAsync(driver, "DriverLicense", driver, DocumentsHost.Png, "doc.png",
            "image/png", key);
        await DocumentsHost.ProblemAsync(other, HttpStatusCode.Conflict, ErrorCodes.StateConflict);

        Assert.Equal(1, host.Objects.Puts);
        var stored = Assert.Single(host.Objects.Objects);
        Assert.Equal(DocumentsHost.Pdf, stored.Value);
        Assert.Matches("^documents/[0-9a-f]{40}$", stored.Key);
        Assert.DoesNotContain(driver.ToString("N"), stored.Key, StringComparison.Ordinal);
        Assert.Equal(0L, await Database.ScalarAsync<long>("SELECT count(*) FROM documents.upload_intents"));
    }

    [PostgresTheory]
    [InlineData(null, "doc.pdf", "application/pdf", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("png", "doc.pdf", "application/pdf", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("png", "doc.png", "image/jpeg", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("jpeg", "photo.JPEG", "image/jpeg", HttpStatusCode.Created)]
    [InlineData("png", "photo.png", "image/png", HttpStatusCode.Created)]
    public async Task TheSignatureExtensionAndMediaTypeMustAgree(string? kind, string fileName, string mediaType,
        HttpStatusCode expected)
    {
        await using var host = await DocumentsHost.StartAsync(Database);
        var driver = host.Actors.Add(BusinessRole.Driver);
        byte[] content = kind switch
        {
            "png" => DocumentsHost.Png,
            "jpeg" => DocumentsHost.Jpeg,
            _ => "not a document at all"u8.ToArray()
        };
        using var response = await host.UploadAsync(driver, "DriverLicense", driver, content, fileName, mediaType);
        Assert.Equal(expected, response.StatusCode);
        if (expected != HttpStatusCode.Created)
        {
            Assert.Empty(host.Objects.Objects);
        }
    }

    [PostgresFact]
    public async Task SizeIsCountedOnTheBytesRead()
    {
        await using var host = await DocumentsHost.StartAsync(Database);
        var driver = host.Actors.Add(BusinessRole.Driver);
        byte[] exact = new byte[10_000_000];
        DocumentsHost.Pdf.CopyTo(exact, 0);

        using var atLimit = await host.UploadAsync(driver, "DriverLicense", driver, exact);
        Assert.Equal(10_000_000,
            (await DocumentsHost.ReadAsync(atLimit, HttpStatusCode.Created)).GetProperty("sizeBytes").GetInt32());
        using var over = await host.UploadAsync(driver, "DriverLicense", driver, [.. exact, 0]);
        await DocumentsHost.ProblemAsync(over, HttpStatusCode.RequestEntityTooLarge, ErrorCodes.PayloadTooLarge);
        using var empty = await host.UploadAsync(driver, "DriverLicense", driver, []);
        await DocumentsHost.ProblemAsync(empty, HttpStatusCode.UnprocessableEntity, ErrorCodes.InvalidInput, "file");
        using var purpose = await host.UploadAsync(driver, "Passport", driver, DocumentsHost.Pdf);
        await DocumentsHost.ProblemAsync(purpose, HttpStatusCode.UnprocessableEntity, ErrorCodes.InvalidInput, "purpose");
        using var json = await host.SendAsync(HttpMethod.Post, "/api/v1/documents", driver, "{}", "k");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, json.StatusCode);
        Assert.Single(host.Objects.Objects);
    }

    [PostgresFact]
    public async Task UploadIsLimitedToTheActorsOwnSubjects()
    {
        await using var host = await DocumentsHost.StartAsync(Database);
        var driver = host.Actors.Add(BusinessRole.Driver);
        var otherDriver = host.Actors.Add(BusinessRole.Driver);
        var shipper = host.Actors.Add(BusinessRole.Shipper);
        var stranger = host.Actors.Add(BusinessRole.Shipper, BusinessRole.Driver);
        var vehicle = host.Vehicles.Add(driver);
        var order = host.Orders.Add(driver, shipper);

        using var foreignLicence = await host.UploadAsync(driver, "DriverLicense", otherDriver, DocumentsHost.Pdf);
        Assert.Equal(HttpStatusCode.NotFound, foreignLicence.StatusCode);
        using var foreignVehicle = await host.UploadAsync(otherDriver, "VehicleDocument", vehicle, DocumentsHost.Pdf);
        Assert.Equal(HttpStatusCode.NotFound, foreignVehicle.StatusCode);
        using var shipperLicence = await host.UploadAsync(shipper, "DriverLicense", shipper, DocumentsHost.Pdf);
        Assert.Equal(HttpStatusCode.Forbidden, shipperLicence.StatusCode);
        using var shipperDelivery = await host.UploadAsync(shipper, "DeliveryEvidence", order, DocumentsHost.Pdf);
        Assert.Equal(HttpStatusCode.NotFound, shipperDelivery.StatusCode);
        using var strangerDispute = await host.UploadAsync(stranger, "DisputeEvidence", order, DocumentsHost.Pdf);
        Assert.Equal(HttpStatusCode.NotFound, strangerDispute.StatusCode);
        using var anonymous = await host.UploadAsync(null, "DriverLicense", driver, DocumentsHost.Pdf);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Empty(host.Objects.Objects);

        var vehicleDocument = await host.UploadedAsync(driver, "VehicleDocument", vehicle);
        Assert.Equal("Pending", vehicleDocument.GetProperty("state").GetString());
        var delivery = await host.UploadedAsync(driver, "DeliveryEvidence", order, DocumentsHost.Jpeg);
        Assert.Equal("Available", delivery.GetProperty("state").GetString());
        var dispute = await host.UploadedAsync(shipper, "DisputeEvidence", order);
        Assert.Equal("Available", dispute.GetProperty("state").GetString());

        host.Actors.Suspend(driver);
        using var suspended = await host.UploadAsync(driver, "DriverLicense", driver, DocumentsHost.Pdf);
        await DocumentsHost.ProblemAsync(suspended, HttpStatusCode.Forbidden, ErrorCodes.AccountSuspended);
    }

    [PostgresFact]
    public async Task AdministratorDecisionAdmitsTheDriverAndVehicle()
    {
        await using var host = await DocumentsHost.StartAsync(Database);
        var driver = host.Actors.Add(BusinessRole.Driver);
        var admin = host.Actors.Add(BusinessRole.Administrator);
        var vehicle = host.Vehicles.Add(driver);
        var licence = await host.UploadedAsync(driver, "DriverLicense", driver);
        var registration = await host.UploadedAsync(driver, "VehicleDocument", vehicle);

        using var queue = await host.SendAsync(HttpMethod.Get, "/api/v1/admin/documents?limit=100", admin);
        var pending = (await DocumentsHost.ReadAsync(queue, HttpStatusCode.OK)).GetProperty("items").EnumerateArray()
            .ToDictionary(item => item.GetProperty("id").GetGuid());
        var licenceItem = pending[licence.GetProperty("id").GetGuid()];
        Assert.Equal($"Водитель {driver:N}", licenceItem.GetProperty("ownerName").GetString());
        Assert.Equal(JsonValueKind.Null, licenceItem.GetProperty("vehicle").ValueKind);
        Assert.False(licenceItem.TryGetProperty("phone", out _));
        var vehicleItem = pending[registration.GetProperty("id").GetGuid()].GetProperty("vehicle");
        Assert.Equal("Фургон", vehicleItem.GetProperty("bodyKind").GetString());
        Assert.Equal("1000", vehicleItem.GetProperty("maxPayloadKg").GetString());
        using var notAdmin = await host.SendAsync(HttpMethod.Get, "/api/v1/admin/documents", driver);
        Assert.Equal(HttpStatusCode.Forbidden, notAdmin.StatusCode);
        using var selfApproval = await host.SendAsync(HttpMethod.Post,
            $"/api/v1/admin/documents/{licence.GetProperty("id").GetGuid()}/approve", driver, key: "a", ifMatch: "\"1\"");
        Assert.Equal(HttpStatusCode.Forbidden, selfApproval.StatusCode);
        using var noVersion = await host.SendAsync(HttpMethod.Post,
            $"/api/v1/admin/documents/{licence.GetProperty("id").GetGuid()}/approve", admin, key: "b");
        Assert.Equal(HttpStatusCode.PreconditionRequired, noVersion.StatusCode);
        using var noReason = await host.SendAsync(HttpMethod.Post,
            $"/api/v1/admin/documents/{registration.GetProperty("id").GetGuid()}/reject", admin, """{"reason":" "}""",
            "c", "\"1\"");
        await DocumentsHost.ProblemAsync(noReason, HttpStatusCode.UnprocessableEntity, ErrorCodes.InvalidInput, "reason");

        Assert.Null(await EligibilityAsync(host, driver, vehicle));
        var approved = await host.DecideAsync(admin, licence, approve: true);
        Assert.Equal("Approved", approved.GetProperty("state").GetString());
        Assert.Equal("2", approved.GetProperty("version").GetString());
        Assert.Null(await EligibilityAsync(host, driver, vehicle));

        var rejected = await host.DecideAsync(admin, registration, approve: false, reason: "Нечитаемый скан");
        Assert.Equal("Нечитаемый скан", rejected.GetProperty("rejectionReason").GetString());
        Assert.Null(await EligibilityAsync(host, driver, vehicle));
        using var twice = await host.SendAsync(HttpMethod.Post,
            $"/api/v1/admin/documents/{registration.GetProperty("id").GetGuid()}/approve", admin, key: "d",
            ifMatch: "\"2\"");
        await DocumentsHost.ProblemAsync(twice, HttpStatusCode.Conflict, ErrorCodes.StateConflict);

        // A new vehicle document needs its own decision; then both subjects are admitted.
        var replacement = await host.UploadedAsync(driver, "VehicleDocument", vehicle, DocumentsHost.Png);
        await host.DecideAsync(admin, replacement, approve: true);
        var eligibility = await EligibilityAsync(host, driver, vehicle);
        Assert.Equal(new DocumentEligibility(licence.GetProperty("id").GetGuid(), 2,
            replacement.GetProperty("id").GetGuid(), 2), eligibility);
        Assert.Null(await EligibilityAsync(host, driver, host.Vehicles.Add(driver)));

        Assert.Equal(3L, await Database.ScalarAsync<long>("""
            SELECT count(*) FROM platform.outbox WHERE routing_key = 'document.reviewed.v1'
              AND body::jsonb -> 'payload' ->> 'ownerId' = $1::text
            """, driver));
        Assert.Equal(1L, await Database.ScalarAsync<long>("""
            SELECT count(*) FROM administration.audit a JOIN platform.outbox o USING(correlation_id)
            WHERE a.actor_id=$1 AND a.resource_id=$2 AND a.reason=$3
                AND a.operation='document.rejected' AND o.routing_key='document.reviewed.v1'
            """, admin, rejected.GetProperty("id").GetGuid(), "Нечитаемый скан"));
        Assert.Equal(1L, await Database.ScalarAsync<long>("""
            SELECT count(*) FROM administration.audit a JOIN platform.outbox o USING(correlation_id)
            WHERE a.actor_id=$1 AND a.resource_id=$2 AND a.operation='document.approved'
                AND o.routing_key='document.reviewed.v1'
            """, admin, approved.GetProperty("id").GetGuid()));
    }

    [PostgresFact]
    public async Task AReplacementWithdrawsTheEarlierApproval()
    {
        await using var host = await DocumentsHost.StartAsync(Database);
        var driver = host.Actors.Add(BusinessRole.Driver);
        var admin = host.Actors.Add(BusinessRole.Administrator);
        var vehicle = host.Vehicles.Add(driver);
        await host.DecideAsync(admin, await host.UploadedAsync(driver, "VehicleDocument", vehicle), approve: true);
        var first = await host.UploadedAsync(driver, "DriverLicense", driver);
        await host.DecideAsync(admin, first, approve: true);
        Assert.NotNull(await EligibilityAsync(host, driver, vehicle));

        var pendingOld = await host.UploadedAsync(driver, "DriverLicense", driver);
        var newest = await host.UploadedAsync(driver, "DriverLicense", driver, DocumentsHost.Jpeg);
        Assert.Null(await EligibilityAsync(host, driver, vehicle));

        using var stale = await host.SendAsync(HttpMethod.Post,
            $"/api/v1/admin/documents/{pendingOld.GetProperty("id").GetGuid()}/approve", admin, key: "x",
            ifMatch: "\"1\"");
        await DocumentsHost.ProblemAsync(stale, HttpStatusCode.Conflict, ErrorCodes.StateConflict);
        using var queue = await host.SendAsync(HttpMethod.Get, "/api/v1/admin/documents?limit=100", admin);
        var ids = (await DocumentsHost.ReadAsync(queue, HttpStatusCode.OK)).GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("id").GetGuid()).ToArray();
        Assert.Contains(newest.GetProperty("id").GetGuid(), ids);
        Assert.DoesNotContain(pendingOld.GetProperty("id").GetGuid(), ids);

        using var mine = await host.SendAsync(HttpMethod.Get, "/api/v1/documents/mine", driver);
        var items = (await DocumentsHost.ReadAsync(mine, HttpStatusCode.OK)).GetProperty("items").EnumerateArray()
            .Where(item => item.GetProperty("purpose").GetString() == "DriverLicense")
            .ToDictionary(item => item.GetProperty("id").GetGuid(), item => item.GetProperty("current").GetBoolean());
        Assert.Equal(3, items.Count);
        Assert.True(items[newest.GetProperty("id").GetGuid()]);
        Assert.False(items[first.GetProperty("id").GetGuid()]);
    }

    [PostgresFact]
    public async Task DownloadLinksFollowCurrentRights()
    {
        await using var host = await DocumentsHost.StartAsync(Database);
        var driver = host.Actors.Add(BusinessRole.Driver);
        var shipper = host.Actors.Add(BusinessRole.Shipper);
        var admin = host.Actors.Add(BusinessRole.Administrator);
        var stranger = host.Actors.Add(BusinessRole.Driver, BusinessRole.Shipper);
        var order = host.Orders.Add(driver, shipper);
        var licence = await host.UploadedAsync(driver, "DriverLicense", driver);
        var evidence = await host.UploadedAsync(driver, "DeliveryEvidence", order, DocumentsHost.Jpeg);

        using var own = await host.SendAsync(HttpMethod.Get,
            $"/api/v1/documents/{licence.GetProperty("id").GetGuid()}/download-url", driver);
        var link = await DocumentsHost.ReadAsync(own, HttpStatusCode.OK);
        Assert.Equal("no-store", own.Headers.CacheControl?.ToString());
        Assert.StartsWith("https://objects.test/documents/", link.GetProperty("url").GetString(), StringComparison.Ordinal);
        var expiresIn = link.GetProperty("expiresAt").GetDateTimeOffset() - DateTimeOffset.UtcNow;
        Assert.InRange(expiresIn, TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(61));

        Assert.Equal(HttpStatusCode.OK, await StatusAsync(licence, admin));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(licence, shipper));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(evidence, shipper));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(evidence, stranger));

        // Rights are read again for every link.
        host.Actors.Suspend(shipper);
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(evidence, shipper));

        async Task<HttpStatusCode> StatusAsync(JsonElement document, Guid user)
        {
            using var response = await host.SendAsync(HttpMethod.Get,
                $"/api/v1/documents/{document.GetProperty("id").GetGuid()}/download-url", user);
            return response.StatusCode;
        }
    }

    [S3Fact(requiresPostgres: true)]
    public async Task DownloadAuthorizationAndExpiryWithRealObjectStorage()
    {
        var options = S3FactAttribute.ReadOptions();
        using var store = new S3DocumentObjectStore(options);
        await store.EnsureBucketAsync(CancellationToken.None);
        await using var host = await DocumentsHost.StartAsync(Database, store);
        var owner = host.Actors.Add(BusinessRole.Driver);
        var admin = host.Actors.Add(BusinessRole.Administrator);
        var stranger = host.Actors.Add(BusinessRole.Driver);
        var document = await host.UploadedAsync(owner, "DriverLicense", owner);
        string path = $"/api/v1/documents/{document.GetProperty("id").GetGuid()}/download-url";

        using var denied = await host.SendAsync(HttpMethod.Get, path, stranger);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

        using var ownerReply = await host.SendAsync(HttpMethod.Get, path, owner);
        var ownerLink = await DocumentsHost.ReadAsync(ownerReply, HttpStatusCode.OK);
        var ownerUrl = new Uri(ownerLink.GetProperty("url").GetString()!);
        using var adminReply = await host.SendAsync(HttpMethod.Get, path, admin);
        var adminLink = await DocumentsHost.ReadAsync(adminReply, HttpStatusCode.OK);
        var adminUrl = new Uri(adminLink.GetProperty("url").GetString()!);

        using var http = new HttpClient();
        try
        {
            Assert.Equal(DocumentsHost.Pdf, await http.GetByteArrayAsync(ownerUrl));
            Assert.Equal(DocumentsHost.Pdf, await http.GetByteArrayAsync(adminUrl));
            using var unsigned = await http.GetAsync(new UriBuilder(ownerUrl) { Query = "" }.Uri);
            Assert.Equal(HttpStatusCode.Forbidden, unsigned.StatusCode);

            var wait = ownerLink.GetProperty("expiresAt").GetDateTimeOffset() - DateTimeOffset.UtcNow;
            await Task.Delay((wait > TimeSpan.Zero ? wait : TimeSpan.Zero) + TimeSpan.FromSeconds(2));
            using var expired = await http.GetAsync(ownerUrl);
            Assert.Equal(HttpStatusCode.Forbidden, expired.StatusCode);
        }
        finally
        {
            string key = Uri.UnescapeDataString(ownerUrl.AbsolutePath[(options.Bucket.Length + 2)..]);
            await store.DeleteAsync(key, CancellationToken.None);
        }
    }

    [PostgresFact]
    public async Task FailuresLeaveNoDocumentAndNoObjectBehind()
    {
        await using var host = await DocumentsHost.StartAsync(Database);
        var driver = host.Actors.Add(BusinessRole.Driver);
        var shipper = host.Actors.Add(BusinessRole.Shipper);
        var order = host.Orders.Add(driver, shipper);

        // The database step fails after the object was written: the object is deleted again.
        host.Orders.FailAfterCalls = 1;
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var response = await host.UploadAsync(driver, "DeliveryEvidence", order, DocumentsHost.Pdf);
            response.EnsureSuccessStatusCode();
        });
        Assert.Empty(host.Objects.Objects);
        Assert.Equal(0L, await Database.ScalarAsync<long>(
            "SELECT count(*) FROM documents.documents WHERE subject_id = $1", order));

        // The object store fails: only the intent remains, and the sweeper clears it once it is old.
        host.Orders.FailAfterCalls = int.MaxValue;
        host.Objects.FailPut = true;
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var response = await host.UploadAsync(driver, "DriverLicense", driver, DocumentsHost.Pdf);
            response.EnsureSuccessStatusCode();
        });
        host.Objects.FailPut = false;
        string orphan = (await Database.ScalarAsync<string>("SELECT object_key FROM documents.upload_intents"))!;
        host.Objects.Objects[orphan] = [1];
        await using (var age = Database.DataSource.CreateCommand(
            "UPDATE documents.upload_intents SET created_at = clock_timestamp() - interval '1 hour'"))
        {
            await age.ExecuteNonQueryAsync();
        }

        await using var scope = host.App.Services.CreateAsyncScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<OrphanSweeper>().SweepAsync(CancellationToken.None));
        Assert.Empty(host.Objects.Objects);
        Assert.Equal(0L, await Database.ScalarAsync<long>("SELECT count(*) FROM documents.upload_intents"));
    }

    [PostgresFact]
    public async Task ReaderLocksRequireTheSharedTransaction()
    {
        await using var host = await DocumentsHost.StartAsync(Database);
        var driver = host.Actors.Add(BusinessRole.Driver);
        var licence = await host.UploadedAsync(driver, "DriverLicense", driver);
        await using var scope = host.App.Services.CreateAsyncScope();
        var reader = scope.ServiceProvider.GetRequiredService<IDocumentReader>();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reader.GetEligibilityAsync(driver, Guid.CreateVersion7(), ReadMode.ForUpdate, CancellationToken.None));
        var snapshot = await reader.GetAsync(licence.GetProperty("id").GetGuid(), ReadMode.Snapshot, CancellationToken.None);
        Assert.Equal(new DocumentSnapshot(licence.GetProperty("id").GetGuid(), 1, driver, driver,
            DocumentPurpose.DriverLicense, DocumentState.Pending), snapshot);
    }

    private static Task<DocumentEligibility?> EligibilityAsync(DocumentsHost host, Guid driver, Guid vehicle) =>
        host.InTransactionAsync((services, ct) =>
            services.GetRequiredService<IDocumentReader>().GetEligibilityAsync(driver, vehicle, ReadMode.ForUpdate, ct));
}
