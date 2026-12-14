using System.Text.Json.Nodes;

using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

using WayCargo.Trips.Contracts.V1;
using WayCargo.Trips.Domain;

namespace WayCargo.Trips.Presentation;

public static class TripsOpenApi
{
    public static void DescribeTrips(this OpenApiOptions options, string bearerScheme)
    {
        options.AddSchemaTransformer((schema, context, _) =>
        {
            var owner = context.JsonPropertyInfo?.DeclaringType;
            if (owner == typeof(TripInput) || owner == typeof(TripSearchSettings))
            {
                switch (context.JsonPropertyInfo!.Name)
                {
                    case "finishMode":
                        schema.Description = owner == typeof(TripInput)
                            ? "Defaults to Fixed on ordinary create. Omit on edit to preserve the stored mode."
                            : "New primary cargo calculations default to Flexible. Historical calculations without a mode use Fixed.";
                        break;
                    case "maxFinishDistanceKm":
                        schema.Minimum = "0";
                        schema.Maximum = "500";
                        schema.MultipleOf = 1;
                        schema.Description = "Maximum straight-line distance from the original finish in whole kilometres. Defaults to 50.";
                        break;
                }
            }
            if ((owner == typeof(TripInput) || owner == typeof(ChangeTripSearchRadius) || owner == typeof(TripSearchSettings)) &&
                context.JsonPropertyInfo!.Name == "searchRadiusKm")
            {
                schema.Minimum = "1";
                schema.Maximum = "500";
                schema.MultipleOf = 1;
                if (owner == typeof(TripInput))
                {
                    schema.Description = $"Defaults to {TripSearchRadius.DefaultKm} km on create. Omit on edit to preserve the stored radius.";
                }
            }

            if (owner?.Namespace?.StartsWith("WayCargo.", StringComparison.Ordinal) == true)
            {
                var propertyType = context.JsonPropertyInfo!.PropertyType;
                var type = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
                if (type == typeof(decimal) || type == typeof(long))
                {
                    schema.Type = propertyType == type ? JsonSchemaType.String : JsonSchemaType.String | JsonSchemaType.Null;
                    schema.Format = null;
                    schema.Pattern = type == typeof(long) ? @"^-?[0-9]+$" : @"^-?[0-9]+(.[0-9]+)?$";
                }
            }

            return Task.CompletedTask;
        });

        options.AddOperationTransformer((operation, context, _) =>
        {
            if (context.Description.ActionDescriptor.EndpointMetadata.OfType<TripsHttpContract>().SingleOrDefault()
                is not { } contract)
            {
                return Task.CompletedTask;
            }

            operation.Security ??= [];
            operation.Security.Add(new OpenApiSecurityRequirement
            {
                [new OpenApiSecuritySchemeReference(bearerScheme, context.Document)] = []
            });
            if (contract.IfMatch)
            {
                AddHeader(operation, "If-Match", "Strong ETag for the current trip version.");
            }

            if (contract.Idempotency)
            {
                AddHeader(operation, "Idempotency-Key", "Same key and payload replay a completed request.");
            }

            if (contract.Example is not null && operation.RequestBody?.Content is { } content &&
                content.TryGetValue("application/json", out var media))
            {
                media.Example = JsonNode.Parse(contract.Example);
            }

            if (contract.ETag && operation.Responses is { } responses &&
                responses.TryGetValue(contract.Create ? "201" : "200", out var response) &&
                response is OpenApiResponse success)
            {
                success.Headers ??= new Dictionary<string, IOpenApiHeader>();
                success.Headers["ETag"] = new OpenApiHeader
                {
                    Description = "Strong ETag for this trip version.",
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                };
                if (contract.Create)
                {
                    success.Headers["Location"] = new OpenApiHeader
                    {
                        Description = "URL of the created trip.",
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

internal sealed record TripsHttpContract(bool ETag = true, bool IfMatch = false, bool Idempotency = false,
    bool Create = false, string? Example = null);
