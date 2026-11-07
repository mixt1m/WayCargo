using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

using Microsoft.AspNetCore.Http;

using WayCargo.BuildingBlocks.Application;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Fleet.Domain;

namespace WayCargo.Fleet.Presentation;

internal static class VehicleJson
{
    private const int MaxBodyBytes = 32 * 1024;
    private static readonly JsonSerializerOptions Options = new(WireJson.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 12
    };

    public static async Task<Result<JsonObject>> ReadAsync(HttpRequest request, CancellationToken ct)
    {
        if (!request.HasJsonContentType())
        {
            return Result<JsonObject>.Failure(new(ErrorCodes.UnsupportedMediaType));
        }

        if (request.ContentLength > MaxBodyBytes)
        {
            return Result<JsonObject>.Failure(new(ErrorCodes.PayloadTooLarge));
        }

        byte[] buffer = new byte[MaxBodyBytes + 1];
        int count = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        if (count > MaxBodyBytes)
        {
            return Result<JsonObject>.Failure(new(ErrorCodes.PayloadTooLarge));
        }

        try
        {
            using var document = JsonDocument.Parse(buffer.AsMemory(0, count),
                new JsonDocumentOptions { MaxDepth = 12, AllowDuplicateProperties = false });
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? Result<JsonObject>.Success(JsonObject.Create(document.RootElement.Clone())!)
                : Result<JsonObject>.Failure(new(ErrorCodes.BadRequest));
        }
        catch (JsonException)
        {
            return Result<JsonObject>.Failure(new(ErrorCodes.BadRequest));
        }
    }

    public static Result<VehicleSpecification> Parse(JsonObject body)
    {
        try
        {
            var spec = body.Deserialize<VehicleSpecification>(Options);
            return Result<VehicleSpecification>.Success(spec!);
        }
        catch (JsonException)
        {
            return Result<VehicleSpecification>.Failure(new(ErrorCodes.BadRequest));
        }
    }

    public static Result<VehicleSpecification> Patch(VehicleSpecification current, JsonObject patch)
    {
        var merged = JsonSerializer.SerializeToNode(current, Options)!.AsObject();
        foreach (var (name, value) in patch)
        {
            merged[name] = value?.DeepClone();
        }

        return Parse(merged);
    }
}
