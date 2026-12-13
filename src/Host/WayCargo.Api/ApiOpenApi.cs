using System.Collections.Immutable;
using System.Text.Json.Nodes;

using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.Cargo.Application;
using WayCargo.Cargo.Presentation;
using WayCargo.Documents.Contracts.V1;
using WayCargo.Identity.Presentation;
using WayCargo.Matching.Infrastructure;

namespace WayCargo.Api;

internal static class ApiOpenApi
{
    internal static void DescribeWireContract(this OpenApiOptions options, IdentityWebOptions web)
    {
        const string refresh = "RefreshCookie";
        options.AddDocumentTransformer((document, _, _) =>
        {
            document.Components ??= new();
            document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
            document.Components.SecuritySchemes[refresh] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.ApiKey,
                In = ParameterLocation.Cookie,
                Name = web.RefreshCookie
            };
            return Task.CompletedTask;
        });

        options.AddSchemaTransformer(async (schema, context, ct) =>
        {
            var type = context.JsonTypeInfo.Type;
            var valueType = Nullable.GetUnderlyingType(type) ?? type;
            if (type == typeof(Money))
            {
                Object(schema, ("amount", new OpenApiSchema { Type = JsonSchemaType.String, Pattern = @"^-?[0-9]{1,16}\.[0-9]{2}$" }),
                    ("currency", StringEnum("RUB")));
            }
            else if (type == typeof(Point))
            {
                Object(schema, ("latitude", Number(-90, 90)), ("longitude", Number(-180, 180)));
            }
            else if (type == typeof(ProblemDetails))
            {
                schema.Properties ??= new Dictionary<string, IOpenApiSchema>();
                schema.Properties["code"] = new OpenApiSchema { Type = JsonSchemaType.String };
                schema.Properties["traceId"] = new OpenApiSchema { Type = JsonSchemaType.String };
                schema.Properties["errors"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.Object,
                    AdditionalProperties = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Array,
                        Items = new OpenApiSchema { Type = JsonSchemaType.String }
                    }
                };
            }
            else if (valueType == typeof(DateTimeOffset))
            {
                schema.Type ??= type == valueType ? JsonSchemaType.String : JsonSchemaType.String | JsonSchemaType.Null;
                schema.Format = "date-time";
            }
            else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ImmutableArray<>))
            {
                schema.Type = JsonSchemaType.Array;
                schema.Items = await context.GetOrCreateSchemaAsync(type.GenericTypeArguments[0], cancellationToken: ct);
            }
            else if (context.JsonPropertyInfo is { DeclaringType: var owner, Name: "state" } && owner == typeof(JobView))
            {
                schema.Enum = StringEnum("Queued", "Running", "Partial", "Completed", "Cancelled", "Failed").Enum;
            }
        });

        options.AddOperationTransformer(async (operation, context, ct) =>
        {
            string? name = operation.OperationId;
            if (name is "IdentityRefresh" or "IdentityLogout")
            {
                operation.Security =
                [
                    new OpenApiSecurityRequirement
                    {
                        [new OpenApiSecuritySchemeReference(refresh, context.Document)] = []
                    }
                ];
                Parameter(operation, web.CsrfHeader, ParameterLocation.Header, "Value of the CSRF cookie.");
                Parameter(operation, web.CsrfCookie, ParameterLocation.Cookie, "Browser-managed CSRF cookie.");
            }

            if (name is "IdentityLogin" or "IdentityRefresh")
                ResponseHeader(operation, "200", "Set-Cookie", "Rotating HttpOnly refresh cookie and readable CSRF cookie.");
            if (name == "IdentityLogout")
                ResponseHeader(operation, "204", "Set-Cookie", "Expires refresh and CSRF cookies.");

            if (name is "CargoCreate" or "CargoPublish" or "CargoCancel" or "DocumentsUpload")
                Parameter(operation, "Idempotency-Key", ParameterLocation.Header, "Reuse for the same command and payload.");
            if (name is "CargoPublish" or "CargoCancel" or "CargoRevise" or "IdentityUpdateProfile")
                Parameter(operation, "If-Match", ParameterLocation.Header, "Strong ETag from the current resource.");

            if (name is "CargoCreate" or "DocumentsUpload" or "ApplicationSubmit" or "Application_approve")
            {
                ResponseHeader(operation, "201", "Location", "URI of the created resource.");
                ResponseHeader(operation, "201", "ETag", "Strong resource version.");
            }
            if (name is "CargoGet" or "CargoPublishedDetails" or "CargoPublish" or "CargoCancel" or "CargoRevise" or "IdentityGetProfile"
                or "IdentityUpdateProfile" or "OrderGet" or "ApplicationGet" or "Application_withdraw" or "Application_reject"
                or "Order_cancel" or "Order_loaded" or "Order_in-transit" or "Order_delivered" or "Order_close")
                ResponseHeader(operation, "200", "ETag", "Strong resource version.");

            if (name is "CargoGet" or "CargoPublishedDetails" or "CargoShipperReviews" or "ReviewOwn" or "CargoListMine" or "CargoPublish" or "CargoCancel"
                or "CargoRevise" or "OrderGet" or "AdminOrder" or "AdminDispute")
                ResponseHeader(operation, "200", "Cache-Control", "private, no-store");
            if (name == "ReviewOwn")
                ResponseHeader(operation, "204", "Cache-Control", "private, no-store");
            if (name == "CargoCreate")
                ResponseHeader(operation, "201", "Cache-Control", "private, no-store");

            if (name is "OrdersMine" or "OrderHistory" or "ApplicationsMine" or "CargoApplications")
            {
                operation.Parameters ??= [];
                operation.Parameters.Add(new OpenApiParameter
                {
                    Name = "limit",
                    In = ParameterLocation.Query,
                    Schema = new OpenApiSchema { Type = JsonSchemaType.Integer, Minimum = "1", Maximum = "100",
                        Default = JsonValue.Create(50) }
                });
                operation.Parameters.Add(new OpenApiParameter
                {
                    Name = "cursor",
                    In = ParameterLocation.Query,
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String, MaxLength = 128 }
                });
            }

            if (name == "DocumentsUpload" && operation.RequestBody!.Content!["multipart/form-data"] is OpenApiMediaType form)
            {
                var schema = new OpenApiSchema();
                Object(schema, ("file", new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" }),
                    ("subjectId", new OpenApiSchema { Type = JsonSchemaType.String, Format = "uuid" }),
                    ("purpose", StringEnum(Enum.GetNames<DocumentPurpose>())));
                form.Schema = schema;
            }
            if (name == "CargoGet" && operation.Responses!["200"].Content!["application/json"] is OpenApiMediaType cargo)
            {
                cargo.Schema = new OpenApiSchema
                {
                    AnyOf = [await context.GetOrCreateSchemaAsync(typeof(CargoDetails), cancellationToken: ct),
                        await context.GetOrCreateSchemaAsync(typeof(CargoCard), cancellationToken: ct)]
                };
            }
            if (name == "CargoPublish" && operation.RequestBody is OpenApiRequestBody publish)
                publish.Required = false;
            if (name == "CargoRevise" && operation.RequestBody!.Content!["application/json"] is OpenApiMediaType patch &&
                await context.GetOrCreateSchemaAsync(typeof(CargoForm), cancellationToken: ct)
                    is OpenApiSchema formSchema)
            {
                patch.Schema = new OpenApiSchema
                {
                    Type = JsonSchemaType.Object,
                    Properties = formSchema.Properties,
                    MinProperties = 1,
                    AdditionalPropertiesAllowed = false
                };
            }
        });
    }

    private static void Object(OpenApiSchema schema, params (string Name, IOpenApiSchema Schema)[] fields)
    {
        schema.Type = JsonSchemaType.Object;
        schema.Properties = fields.ToDictionary(field => field.Name, field => field.Schema, StringComparer.Ordinal);
        schema.Required = fields.Select(field => field.Name).ToHashSet(StringComparer.Ordinal);
    }

    private static OpenApiSchema Number(int minimum, int maximum) => new()
    {
        Type = JsonSchemaType.Number,
        Minimum = minimum.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Maximum = maximum.ToString(System.Globalization.CultureInfo.InvariantCulture)
    };

    private static OpenApiSchema StringEnum(params string[] values) => new()
    {
        Type = JsonSchemaType.String,
        Enum = [.. values.Select(value => JsonValue.Create(value))]
    };

    private static void Parameter(OpenApiOperation operation, string name, ParameterLocation location, string description)
    {
        operation.Parameters ??= [];
        operation.Parameters.Add(new OpenApiParameter
        {
            Name = name,
            In = location,
            Required = true,
            Description = description,
            Schema = new OpenApiSchema { Type = JsonSchemaType.String }
        });
    }

    private static void ResponseHeader(OpenApiOperation operation, string status, string name, string description)
    {
        if (operation.Responses?.TryGetValue(status, out var item) != true || item is not OpenApiResponse response)
            return;
        response.Headers ??= new Dictionary<string, IOpenApiHeader>();
        response.Headers.TryAdd(name, new OpenApiHeader
        {
            Description = description,
            Schema = new OpenApiSchema { Type = JsonSchemaType.String }
        });
    }
}
