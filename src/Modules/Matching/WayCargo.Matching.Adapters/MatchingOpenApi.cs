using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

using System.Text.Json.Nodes;

namespace WayCargo.Matching.Presentation;

public static class MatchingOpenApi
{
    public static void DescribeMatching(this OpenApiOptions options, string bearerScheme)
    {
        options.AddDocumentTransformer((document, _, _) =>
        {
            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
            document.Components.SecuritySchemes.TryAdd(bearerScheme,
                new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer" });
            return Task.CompletedTask;
        });
        options.AddSchemaTransformer((schema, context, _) =>
        {
            if (context.JsonPropertyInfo is { } property &&
                property.DeclaringType?.Namespace?.StartsWith("WayCargo.", StringComparison.Ordinal) == true &&
                (property.PropertyType == typeof(decimal) || property.PropertyType == typeof(long)))
            {
                schema.Type = JsonSchemaType.String;
                schema.Format = null;
                schema.Pattern = property.PropertyType == typeof(long) ? @"^-?[0-9]+$" : @"^-?[0-9]+(\.[0-9]+)?$";
            }
            return Task.CompletedTask;
        });
        options.AddOperationTransformer((operation, context, _) =>
        {
            if (operation.OperationId?.StartsWith("Matching", StringComparison.Ordinal) != true) return Task.CompletedTask;
            operation.Security ??= [];
            operation.Security.Add(new OpenApiSecurityRequirement
            {
                [new OpenApiSecuritySchemeReference(bearerScheme, context.Document)] = []
            });
            foreach (var header in operation.Parameters?.OfType<OpenApiParameter>() ?? [])
            {
                if (header.In != ParameterLocation.Header) continue;
                header.Required = true;
                header.Example = JsonValue.Create(header.Name == "If-Match" ? "\"2\"" : "matching-request-001");
            }
            if (operation.Responses is { } responses)
            {
                foreach (var status in new[] { "400", "401", "403", "404", "409", "412", "422", "428", "429", "503" })
                    responses.TryAdd(status, new OpenApiResponse { Description = "Problem Details" });
                if (responses.TryGetValue("202", out var accepted) && accepted is OpenApiResponse response)
                {
                    response.Headers ??= new Dictionary<string, IOpenApiHeader>();
                    response.Headers["Location"] = new OpenApiHeader { Schema = new OpenApiSchema { Type = JsonSchemaType.String } };
                }
            }
            return Task.CompletedTask;
        });
    }
}