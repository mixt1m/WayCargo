using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace WayCargo.Orders.Presentation;

public static class OrdersOpenApi
{
    public static void DescribeOrders(this OpenApiOptions options, string bearerScheme)
    {
        options.AddSchemaTransformer((schema, context, _) =>
        {
            if (context.JsonTypeInfo.Type == typeof(SubmitApplicationRequest) && context.JsonPropertyInfo is null)
            {
                schema.OneOf = [Submission("recommendationId", "primaryCalculationId"),
                    Submission("primaryCalculationId", "recommendationId")];
            }
            if (context.JsonPropertyInfo is { DeclaringType: var owner, Name: "acceptFinishChange" } &&
                owner == typeof(SubmitApplicationRequest))
                schema.Description = "Set to true to accept the finish change shown on the selected recommendation.";
            if (context.JsonPropertyInfo?.DeclaringType.Namespace?.StartsWith("WayCargo.", StringComparison.Ordinal) == true)
            {
                var propertyType = context.JsonPropertyInfo.PropertyType;
                var type = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
                if (type == typeof(decimal) || type == typeof(long))
                {
                    schema.Type = propertyType == type ? JsonSchemaType.String : JsonSchemaType.String | JsonSchemaType.Null;
                    schema.Format = null;
                    schema.Pattern = type == typeof(long) ? @"^-?[0-9]+$" : @"^-?[0-9]+(\.[0-9]+)?$";
                }
            }
            return Task.CompletedTask;
        });
        options.AddOperationTransformer((operation, context, _) =>
        {
            var path = context.Description.RelativePath;
            if (path?.EndsWith("/review", StringComparison.Ordinal) == true ||
                path?.EndsWith("/disputes", StringComparison.Ordinal) == true)
                return Task.CompletedTask;
            if (path?.Contains("transport-applications", StringComparison.Ordinal) != true &&
                path?.StartsWith("api/v1/orders/", StringComparison.Ordinal) != true)
                return Task.CompletedTask;
            operation.Security ??= [];
            operation.Security.Add(new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(bearerScheme, context.Document)] = [] });
            if (context.Description.HttpMethod == "POST")
            {
                Header(operation, "Idempotency-Key");
                if (context.Description.ParameterDescriptions.Any(parameter => parameter.Name == "id")) Header(operation, "If-Match");
            }
            return Task.CompletedTask;
        });
    }

    private static OpenApiSchema Submission(string id, string unusedId) => new()
    {
        Type = JsonSchemaType.Object,
        Required = new HashSet<string>(StringComparer.Ordinal) { id },
        Properties = new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal)
        {
            [id] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "uuid" },
            [unusedId] = new OpenApiSchema { Type = JsonSchemaType.Null }
        }
    };

    private static void Header(OpenApiOperation operation, string name)
    {
        operation.Parameters ??= [];
        operation.Parameters.Add(new OpenApiParameter { Name = name, In = ParameterLocation.Header, Required = true,
            Schema = new OpenApiSchema { Type = JsonSchemaType.String } });
    }
}
