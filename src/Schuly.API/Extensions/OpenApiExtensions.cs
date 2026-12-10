using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Schuly.API.ApiKeys;
using Microsoft.OpenApi;
using Scalar.AspNetCore;

namespace Schuly.API.Extensions
{
    public static class OpenApiExtensions
    {
        // OpenAPI 3.0 document generation with the bearer security scheme applied to
        // every operation, so Scalar's Authorize works.
        // 3.0 (not 3.1) because the app's dart-dio client generator can't parse the
        // JSON Schema 2020-12 constructs that OpenAPI 3.1 emits.
        public static IServiceCollection AddSchulyOpenApi(this IServiceCollection services, IConfiguration configuration)
        {
            services.AddEndpointsApiExplorer();
            services.AddOpenApi(options =>
            {
                ConfigureCommon(options);

                options.AddDocumentTransformer((document, context, cancellationToken) =>
                {
                    document.Components ??= new OpenApiComponents();
                    document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
                    document.Components.SecuritySchemes["Bearer"] = new OpenApiSecurityScheme
                    {
                        Type = SecuritySchemeType.Http,
                        Scheme = "bearer",
                        BearerFormat = "JWT"
                    };
                    document.Components.SecuritySchemes[ApiKeyScheme] = ApiKeySecurityScheme();

                    foreach (var pathItem in document.Paths.Values)
                    {
                        if (pathItem.Operations is null)
                            continue;

                        foreach (var operation in pathItem.Operations.Values)
                        {
                            operation.Security ??= [];
                            operation.Security.Add(new OpenApiSecurityRequirement
                            {
                                [new OpenApiSecuritySchemeReference("Bearer", document)] = []
                            });
                        }
                    }

                    return Task.CompletedTask;
                });
                // An endpoint that accepts an API key says so: either a sign-in token or a key works there, and the operation names the scopes the key needs.
                options.AddOperationTransformer((operation, context, cancellationToken) =>
                {
                    var access = AccessOf(context.Description);
                    if (access.Count == 0)
                        return Task.CompletedTask;
                    operation.Security ??= [];
                    operation.Security.Add(new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(ApiKeyScheme, context.Document)] = [] });
                    Describe(operation, access);
                    return Task.CompletedTask;
                });
            });

            services.AddOpenApi(PublicDocument, options =>
            {
                ConfigureCommon(options);
                // Exactly the endpoints that carry [ApiKeyAccess]: the document is generated from the same attribute that gates keys at runtime, so it cannot drift.
                options.ShouldInclude = description => AccessOf(description).Count > 0;
                options.AddDocumentTransformer((document, context, cancellationToken) =>
                {
                    document.Info = new OpenApiInfo { Title = "Schuly public API", Version = "v1", Description = PublicDescription };
                    document.Components ??= new OpenApiComponents();
                    document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
                    document.Components.SecuritySchemes[ApiKeyScheme] = ApiKeySecurityScheme();
                    return Task.CompletedTask;
                });
                options.AddOperationTransformer((operation, context, cancellationToken) =>
                {
                    var access = AccessOf(context.Description);
                    var descriptor = context.Description.ActionDescriptor as Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor;
                    if (descriptor is not null)
                    {
                        operation.OperationId = $"{descriptor.ControllerName}_{descriptor.ActionName}";
                        operation.Tags = new HashSet<OpenApiTagReference> { new(descriptor.ControllerName, context.Document) };
                    }
                    operation.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(ApiKeyScheme, context.Document)] = [] }];
                    Describe(operation, access);
                    return Task.CompletedTask;
                });
            });
            return services;
        }

        public const string PublicDocument = "public";
        public const string ApiKeyScheme = "ApiKey";

        private const string PublicDescription = "The part of the Schuly REST API that a personal API key may call. It only ever returns and changes the data of the key's owner.\n\n"
            + "**Create a key** on the MCP page in Schuly (Account > MCP > API keys). The key is shown once. Send it as `Authorization: Bearer schuly_pat_...`. "
            + "Keys have the permissions you chose when you created them (per area: none, read, read and write); each operation below names the scopes it needs, and a key without them gets 403. "
            + "Every endpoint not listed here answers 403 to a key, and a key can never manage keys, sign-ins or linked accounts.\n\n"
            + "**Rate limit:** 120 requests per minute per key (429 with `Retry-After` beyond that). The same key also works for the MCP server at `/mcp`.\n\n"
            + "Calls are recorded per key (method, route and status, never the request or response) and are visible to you next to the key.";

        private static OpenApiSecurityScheme ApiKeySecurityScheme() => new()
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "Schuly API key (schuly_pat_...)",
            Description = "A personal API key created on the MCP page in Schuly. Only the endpoints marked with an area scope accept it.",
        };

        private static List<ApiKeyAccessAttribute> AccessOf(Microsoft.AspNetCore.Mvc.ApiExplorer.ApiDescription description) =>
            description.ActionDescriptor.EndpointMetadata.OfType<ApiKeyAccessAttribute>().ToList();

        private static void Describe(OpenApiOperation operation, List<ApiKeyAccessAttribute> access)
        {
            var scopes = access.Select(a => a.Scope).ToList();
            operation.Description = (operation.Description is { Length: > 0 } d ? d + "\n\n" : string.Empty) + "Needs an API key with " + string.Join(" and ", scopes.Select(x => $"`{x}`")) + ".";
            operation.Extensions ??= new Dictionary<string, IOpenApiExtension>();
            operation.Extensions["x-schuly-scope"] = new JsonNodeExtension(new JsonArray(scopes.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()));
        }

        private static void ConfigureCommon(OpenApiOptions options)
        {
            options.OpenApiVersion = OpenApiSpecVersion.OpenApi3_0;

            // .NET 10's OpenAPI emits numeric types with a format + pattern but no
            // "type" keyword, which makes the dart-dio generator fall back to a
            // freeform JsonObject. Restore the explicit type so the client gets num/int.
            options.AddSchemaTransformer((schema, context, cancellationToken) =>
            {
                var type = Nullable.GetUnderlyingType(context.JsonTypeInfo.Type) ?? context.JsonTypeInfo.Type;

                // Preserve any existing nullability (the Null flag → "nullable": true).
                var nullFlag = (schema.Type ?? default) & JsonSchemaType.Null;

                if (type == typeof(decimal) || type == typeof(double) || type == typeof(float))
                    schema.Type = JsonSchemaType.Number | nullFlag;
                else if (type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte))
                    schema.Type = JsonSchemaType.Integer | nullFlag;
                return Task.CompletedTask;
            });
        }

        // Serves the OpenAPI document at /openapi/v1.json and the Scalar API reference
        // at /scalar. Both are AllowAnonymous so the global RequireAuthenticatedUser
        // fallback policy doesn't 401 them (Scalar + the Dart generator fetch the spec).
        // The public API document is served in every environment (it describes only what API keys may call and holds nothing private); the full v1 document and Scalar stay development-only.
        public static WebApplication MapSchulyPublicApiDocument(this WebApplication app)
        {
            app.MapOpenApi("/openapi/{documentName:regex(^" + PublicDocument + "$)}.json").AllowAnonymous();
            return app;
        }

        public static WebApplication MapSchulyApiReference(this WebApplication app)
        {
            app.MapOpenApi().AllowAnonymous();
            app.MapScalarApiReference(options =>
            {
                options
                    .WithTitle("Schuly API")
                    .AddDocument("v1", routePattern: "/openapi/{documentName}.json")
                    .AddDocument(PublicDocument, "Public API (API keys)", "/openapi/{documentName}.json")
                    .AddPreferredSecuritySchemes("Bearer", ApiKeyScheme);
            }).AllowAnonymous();
            return app;
        }
    }
}
