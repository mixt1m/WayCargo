using System.Text.Json.Nodes;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Fleet.Domain;

namespace WayCargo.Fleet.Presentation;

public static class FleetOpenApi
{
    // Use the scheme name registered by the shared host in its OpenAPI document.
    public static void DescribeFleet(this OpenApiOptions options, string bearerScheme)
    {
        options.AddSchemaTransformer((schema, context, _) =>
        {
            var property = context.JsonPropertyInfo;
            if (property is not null && property.DeclaringType == typeof(VehiclePatchDocument) &&
                property.Name is "bodyKind" or "supports" or "tags")
            {
                schema.Type = schema.Type & ~JsonSchemaType.Null;
            }

            if (property is not null && property.DeclaringType is { } owner &&
                (owner == typeof(VehicleSpecification) || owner == typeof(VehicleSpecSnapshot) ||
                 owner == typeof(VehiclePatchDocument) || owner == typeof(Support) || owner == typeof(Temperature)))
            {
                var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
                if (type == typeof(decimal) || type == typeof(long))
                {
                    bool allowsNull = Nullable.GetUnderlyingType(property.PropertyType) is not null &&
                        !(owner == typeof(VehiclePatchDocument) && (property.Name is "maxPayloadKg" or "maxGrossKg"));
                    schema.Type = allowsNull ? JsonSchemaType.String | JsonSchemaType.Null : JsonSchemaType.String;
                    schema.Format = null;
                    schema.Pattern = type == typeof(decimal) ? @"^-?[0-9]+(\.[0-9]+)?$" : @"^[1-9][0-9]*$";
                }
            }

            return Task.CompletedTask;
        });

        options.AddOperationTransformer((operation, context, _) =>
        {
            if (context.Description.ActionDescriptor.EndpointMetadata.OfType<FleetHttpContract>().SingleOrDefault()
                is not { } fleet)
            {
                return Task.CompletedTask;
            }

            operation.Security ??= [];
            operation.Security.Add(new OpenApiSecurityRequirement
            {
                [new OpenApiSecuritySchemeReference(bearerScheme, context.Document)] = []
            });

            if (fleet.Idempotency)
            {
                AddHeader(operation, "Idempotency-Key", "Same key and payload replay a completed request.");
            }

            if (fleet.IfMatch)
            {
                AddHeader(operation, "If-Match", "Strong ETag for the version being changed.");
            }

            if (fleet.Example is not null && operation.RequestBody?.Content is { } content &&
                content.TryGetValue("application/json", out var mediaType))
            {
                mediaType.Example = JsonNode.Parse(fleet.Example);
            }

            if (fleet.ETag && operation.Responses is { } responses &&
                responses.TryGetValue(fleet.Idempotency && !fleet.IfMatch ? "201" : "200", out var response) &&
                response is OpenApiResponse success)
            {
                success.Headers ??= new Dictionary<string, IOpenApiHeader>();
                success.Headers["ETag"] = new OpenApiHeader
                {
                    Description = "Strong ETag with the Fleet specification version.",
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                };
                if (fleet.Idempotency && !fleet.IfMatch)
                {
                    success.Headers["Location"] = new OpenApiHeader
                    {
                        Description = "URL of the created vehicle.",
                        Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                    };
                }
            }

            return Task.CompletedTask;
        });
    }

    private static void AddHeader(OpenApiOperation operation, string name, string description)
    {
        operation.Parameters ??= [];
        operation.Parameters.Add(new OpenApiParameter
        {
            Name = name,
            In = ParameterLocation.Header,
            Required = true,
            Description = description,
            Schema = new OpenApiSchema { Type = JsonSchemaType.String }
        });
    }
}

internal sealed record FleetHttpContract(bool ETag = true, bool IfMatch = false, bool Idempotency = false,
    string? Example = null);

// PATCH allows independent omission of each field. Supplied geometry objects replace the whole field.
internal sealed class VehiclePatchDocument
{
    public string? BodyKind { get; init; }
    public SizeMm? Interior { get; init; }
    public RearDoor? Door { get; init; }
    public decimal? MaxPayloadKg { get; init; }
    public decimal? MaxGrossKg { get; init; }
    public SizeMm? Exterior { get; init; }
    public decimal? TareKg { get; init; }
    public Support[]? Supports { get; init; }
    public Temperature? OperatingRange { get; init; }
    public string[]? Tags { get; init; }
}
