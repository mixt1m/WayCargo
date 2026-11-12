using System.Text.Json.Nodes;

using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

using WayCargo.Tracking.Application;

namespace WayCargo.Tracking.Presentation;

public static class TrackingOpenApi
{
    // The host owns the definition of the shared Bearer security scheme.
    public static void DescribeTracking(this OpenApiOptions options, string bearerScheme)
    {
        options.AddSchemaTransformer((schema, context, _) =>
        {
            if (context.JsonPropertyInfo is { DeclaringType: var owner, Name: "samples" } && owner == typeof(GpsBatch))
            {
                schema.MinItems = 1;
                schema.MaxItems = TrackingOptions.MaxBatchSize;
            }
            if (context.JsonPropertyInfo is { DeclaringType: var position, Name: "id" } && position == typeof(GpsPosition))
            {
                schema.Type = JsonSchemaType.String;
                schema.Format = null;
                schema.Pattern = "^[0-9]+$";
            }
            return Task.CompletedTask;
        });
        options.AddOperationTransformer((operation, context, _) =>
        {
            var name = context.Description.ActionDescriptor.EndpointMetadata
                .OfType<Microsoft.AspNetCore.Routing.IEndpointNameMetadata>().SingleOrDefault()?.EndpointName;
            if (name?.StartsWith("Tracking", StringComparison.Ordinal) != true)
            {
                return Task.CompletedTask;
            }
            operation.Security ??= [];
            operation.Security.Add(new OpenApiSecurityRequirement
            {
                [new OpenApiSecuritySchemeReference(bearerScheme, context.Document)] = []
            });
            if (name == "TrackingRecordSamples" && operation.RequestBody?.Content is { } content &&
                content.TryGetValue("application/json", out var media))
            {
                media.Example = JsonNode.Parse("""
                    {"samples":[{"clientSampleId":"019ac811-eeee-7000-8000-000000000001",
                    "recordedAt":"2026-12-09T10:00:00Z","latitude":55,"longitude":37,"accuracyMeters":12}]}
                    """);
            }
            return Task.CompletedTask;
        });
    }
}
