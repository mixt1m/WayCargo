using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

using Npgsql;

using WayCargo.Administration.Contracts.V1;
using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.BuildingBlocks.Persistence.Postgres;
using WayCargo.BuildingBlocks.Presentation;
using WayCargo.Identity.Application;
using WayCargo.Identity.Contracts.V1;
using WayCargo.Identity.Domain;

namespace WayCargo.Identity.Presentation;

public sealed record SuspendAccountRequest(string Reason);
public sealed record AdminUser(ActorSnapshot Account, DateTimeOffset CreatedAt, string DisplayName, string? Email,
    string? Phone, DateTimeOffset? SuspendedAt, string? SuspensionReason);
public sealed record AdminUsersPage(IReadOnlyList<AdminUser> Items, string? NextCursor);

public static class IdentityAdminEndpoints
{
    public static IEndpointRouteBuilder MapIdentityAdministration(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/admin/users").WithTags("Administration")
            .RequireAuthorization(policy => policy.RequireRole(nameof(BusinessRole.Administrator)));
        group.MapGet("", List).WithName("AdminUsers").Produces<AdminUsersPage>().ProducesProblem(400)
            .ProducesProblem(401).ProducesProblem(403);
        group.MapPost("/{id:guid}/suspend", Suspend).WithName("AdminSuspendUser")
            .Accepts<SuspendAccountRequest>("application/json").Produces<ActorSnapshot>()
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404)
            .ProducesProblem(409).ProducesProblem(412).ProducesProblem(413).ProducesProblem(415)
            .ProducesProblem(422).ProducesProblem(428);
        return endpoints;
    }

    private static Task<IResult> List(HttpContext http, ICurrentActor current, IActorReader actors, PostgresUnitOfWork uow,
        CancellationToken ct) => VersionedRequest.HandleAsync(http, async () =>
    {
        await RequireAdminAsync(actors, ActorId(current), ReadMode.Snapshot, ct);
        var (limit, after) = TimestampCursor.Read(http.Request.Query);
        const string select = """
            SELECT u.id,u.version,u.status,u.email_confirmed,u.created_at,
                array(SELECT r.name FROM identity.user_roles ur JOIN identity.roles r ON r.id=ur.role_id
                      WHERE ur.user_id=u.id ORDER BY r.name),
                u.display_name,u.email,u.phone_number,u.suspended_at,u.suspension_reason
            FROM identity.users u
            """;
        const string tail = " ORDER BY u.created_at DESC,u.id DESC LIMIT $1";
        await using var command = uow.CreateCommand(after is null ? select + tail :
            select + " WHERE (u.created_at,u.id) < ($2,$3)" + tail);
        command.Parameters.AddWithValue(limit + 1);
        if (after is not null)
        {
            command.Parameters.AddWithValue(after.At);
            command.Parameters.AddWithValue(after.Id);
        }

        await using var reader = await command.ExecuteReaderAsync(ct);
        List<AdminUser> users = [];
        while (await reader.ReadAsync(ct))
            users.Add(new(new(reader.GetGuid(0), reader.GetInt64(1), reader.GetString(2) == nameof(AccountStatus.Active),
                reader.GetBoolean(3), [.. reader.GetFieldValue<string[]>(5).Select(Enum.Parse<BusinessRole>)]),
                reader.GetFieldValue<DateTimeOffset>(4), reader.GetString(6), Text(7), Text(8),
                reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9), Text(10)));

        if (users.Count <= limit) return TypedResults.Ok(new AdminUsersPage(users, null));
        users.RemoveAt(limit);
        return TypedResults.Ok(new AdminUsersPage(users, new TimestampCursor(users[^1].CreatedAt, users[^1].Account.Id).Encode()));

        string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
    });

    private static Task<IResult> Suspend(Guid id, HttpContext http, ICurrentActor current, IActorReader actors,
        AccountAdministration accounts, IIdempotentExecution commands, IAdministrativeAuditWriter audit,
        PostgresUnitOfWork uow, CancellationToken ct) => VersionedRequest.HandleAsync(http, async () =>
    {
        Guid admin = ActorId(current);
        var body = await JsonBody.ReadAsync<SuspendAccountRequest>(http.Request, WireJson.Options, ct, 8192);
        if (!body.IsSuccess) return HttpProblems.FromError(http, body.Error);
        string reason = body.Value.Reason;
        if (!AccountRules.IsReason(reason) || reason.Contains('\0'))
            throw new ContractFailure(ErrorCodes.InvalidInput);

        var key = new IdempotentRequest(admin, "user.suspend", VersionedRequest.ReadKey(http.Request),
            WireJson.Sha256(new { id, reason, match = http.Request.Headers.IfMatch.ToString() }));
        ActorSnapshot? target = null;
        var result = await commands.RunAsync(key, async token =>
        {
            // Lock Identity rows in UUID order even when two administrators target each other.
            if (id.CompareTo(admin) < 0) target = await actors.GetAsync(id, ReadMode.ForUpdate, token);
            await RequireAdminAsync(actors, admin, ReadMode.ForUpdate, token);
        }, async token =>
        {
            target ??= await actors.GetAsync(id, ReadMode.ForUpdate, token) ?? throw new ContractFailure(ErrorCodes.NotFound);
            VersionedRequest.CheckVersion(http.Request, target.Version);
            var correlation = Guid.CreateVersion7();
            var suspended = await accounts.SuspendAsync(id, reason, correlation, token);
            if (!suspended.IsSuccess) throw new ContractFailure(suspended.Error.Code);
            if (suspended.Value.Version != target.Version)
                await audit.AppendAsync(new(admin, "user.suspended", id, reason.Trim(), correlation,
                    await uow.DatabaseNowAsync(token)), token);
            return suspended.Value;
        }, ct);
        http.Response.Headers.ETag = VersionETag.Format(result.Version);
        return TypedResults.Ok(result);
    });

    private static Guid ActorId(ICurrentActor current) =>
        current.UserId ?? throw new ContractFailure(ErrorCodes.Unauthorized);

    private static async Task RequireAdminAsync(IActorReader actors, Guid id, ReadMode mode, CancellationToken ct)
    {
        if (await actors.GetAsync(id, mode, ct) is not { Enabled: true, EmailConfirmed: true } actor ||
            !actor.Roles.Contains(BusinessRole.Administrator))
            throw new ContractFailure(ErrorCodes.Forbidden);
    }
}
