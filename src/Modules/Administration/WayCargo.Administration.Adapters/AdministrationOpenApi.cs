using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.OpenApi;

namespace WayCargo.Administration.Presentation;

public static class AdministrationOpenApi
{
    private static readonly HashSet<string> Mutations =
    [
        "NotificationMarkRead", "ReviewCreate", "AdminModerateReview", "OpenDispute", "ResolveDispute",
        "AdminSuspendUser", "DocumentsApprove", "DocumentsReject"
    ];

    private static readonly HashSet<string> ProtectedReads =
    [
        "NotificationsList", "DisputeGet", "OrderDisputes", "AdminDispute", "AdminDisputes", "AdministrativeAudit", "AdminOrders", "AdminUsers",
        "AdminReview", "AdminReviews", "AdminOrder", "DocumentsListForReview", "ReviewOwn", "CargoShipperReviews"
    ];

    public static void DescribeA06(this OpenApiOptions options, string bearerScheme = "Bearer")
    {
        options.AddDocumentTransformer((document, _, _) =>
        {
            document.Components ??= new();
            document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
            document.Components.SecuritySchemes.TryAdd(bearerScheme, new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT"
            });
            return Task.CompletedTask;
        });
        options.AddOperationTransformer((operation, context, _) =>
        {
            string? name = context.Description.ActionDescriptor.EndpointMetadata.OfType<IEndpointNameMetadata>()
                .LastOrDefault()?.EndpointName;
            if (name == "DriverReviews")
            {
                Pagination(operation);
                return Task.CompletedTask;
            }
            if (name is null || !Mutations.Contains(name) && !ProtectedReads.Contains(name))
                return Task.CompletedTask;

            operation.Security ??= [];
            if (operation.Security.Count == 0)
                operation.Security.Add(new OpenApiSecurityRequirement
                {
                    [new OpenApiSecuritySchemeReference(bearerScheme, context.Document)] = []
                });
            if (Mutations.Contains(name))
            {
                Parameter(operation, "Idempotency-Key", ParameterLocation.Header, true);
                if (name != "ReviewCreate") Parameter(operation, "If-Match", ParameterLocation.Header, true);
            }
            else if (name is "NotificationsList" or "AdminDisputes" or "AdministrativeAudit" or "AdminOrders" or
                "AdminUsers" or "AdminReviews" or "DocumentsListForReview" or "CargoShipperReviews")
            {
                Pagination(operation);
            }
            if (Mutations.Contains(name) || name is "DisputeGet" or "AdminDispute" or "AdminReview")
            {
                bool created = name is "OpenDispute" or "ReviewCreate";
                if (operation.Responses?.TryGetValue(created ? "201" : "200", out var response) == true &&
                    response is OpenApiResponse success)
                {
                    success.Headers ??= new Dictionary<string, IOpenApiHeader>();
                    success.Headers.TryAdd("ETag", new OpenApiHeader
                    {
                        Description = "Current resource version",
                        Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                    });
                    if (created)
                        success.Headers.TryAdd("Location", new OpenApiHeader
                        {
                            Description = "URI of the created resource",
                            Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                        });
                }
            }
            return Task.CompletedTask;
        });
        options.AddSchemaTransformer((schema, context, _) =>
        {
            var property = context.JsonPropertyInfo;
            if (property?.DeclaringType.Namespace?.StartsWith("WayCargo.", StringComparison.Ordinal) == true)
            {
                var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
                if (type == typeof(decimal) || type == typeof(long))
                {
                    schema.Type = property.PropertyType == type ? JsonSchemaType.String : JsonSchemaType.String | JsonSchemaType.Null;
                    schema.Format = null;
                    schema.Pattern = type == typeof(long) ? @"^-?[0-9]+$" : @"^-?[0-9]+(\.[0-9]+)?$";
                }
            }
            return Task.CompletedTask;
        });
    }

    private static void Pagination(OpenApiOperation operation)
    {
        Parameter(operation, "cursor", ParameterLocation.Query, false);
        Parameter(operation, "limit", ParameterLocation.Query, false);
    }

    private static void Parameter(OpenApiOperation operation, string name, ParameterLocation location, bool required)
    {
        operation.Parameters ??= [];
        if (operation.Parameters.Any(parameter => parameter.Name == name && parameter.In == location)) return;
        operation.Parameters.Add(new OpenApiParameter
        {
            Name = name,
            In = location,
            Required = required,
            Schema = name == "limit"
                ? new OpenApiSchema { Type = JsonSchemaType.Integer, Minimum = "1", Maximum = "100" }
                : new OpenApiSchema { Type = JsonSchemaType.String }
        });
    }
}
