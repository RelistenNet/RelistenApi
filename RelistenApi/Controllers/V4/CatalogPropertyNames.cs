using System.Linq;
using System.Text.Json;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Relisten.Controllers.V4;

/// <summary>Swagger starts with MVC's shared naming defaults. V4 writes its own JSON.</summary>
internal sealed class CatalogPropertyNames : ISchemaFilter
{
    public void Apply(IOpenApiSchema schema, SchemaFilterContext context)
    {
        // Search passes through raw JsonElement payloads with their original keys.
        if (
            context.DocumentName != "v4"
            || context.Type == typeof(JsonElement)
            || schema is not OpenApiSchema { Properties: { } properties } model
        )
        {
            return;
        }

        var resolver = CatalogJsonResult.Resolver;
        model.Properties = properties.ToDictionary(
            p => resolver.GetResolvedPropertyName(p.Key),
            p => p.Value
        );
        model.Required = model.Required?.Select(resolver.GetResolvedPropertyName).ToHashSet();
    }
}
