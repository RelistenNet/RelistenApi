using System.Collections.Generic;
using System.Linq;
using Microsoft.OpenApi;
using Relisten.Search;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Relisten.Controllers.V4;

/// <summary>Documents the HTTP publication rules shared by native catalog controllers.</summary>
internal sealed class CatalogHttpResponseSchema : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (context.ApiDescription.GroupName != "v4")
        {
            return;
        }

        foreach (var (status, value) in operation.Responses!)
        {
            if (
                int.TryParse(status, out var code)
                && code >= 400
                && value is OpenApiResponse { Content.Count: > 0 } response
            )
            {
                // Failure() publishes ProblemDetails explicitly, even when the
                // controller's successful responses use Produces(application/json).
                response.Content = new Dictionary<string, OpenApiMediaType>
                {
                    ["application/problem+json"] = response.Content!.Values.Single(),
                };
            }
        }

        if (
            context.MethodInfo.DeclaringType == typeof(CatalogPerformanceController)
            && context.MethodInfo.Name == nameof(CatalogPerformanceController.SearchShows)
        )
        {
            var json = new OpenApiMediaType();
            operation.RequestBody = new OpenApiRequestBody
            {
                Required = true,
                Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = json },
            };
            operation.Summary =
                "Find concerts using median song durations and counts across recordings.";
            json.Schema = context.SchemaGenerator.GenerateSchema(
                typeof(ShowSearchQuery),
                context.SchemaRepository
            );
            json.Example = System.Text.Json.Nodes.JsonNode.Parse(
                """
                {"years":{"min":1997,"max":1997},"songs":[{"key":"tw","song_id":"song_hf5bcx7b",
                  "duration":{"measure":"longest","min_seconds":1200}}],"sort":{"by":"longest_seconds","key":"tw"}}
                """
            );
        }

        // Random and live history are the two no-store GETs. POSTs never revalidate.
        if (
            context.ApiDescription.HttpMethod != "GET"
            || context.MethodInfo.DeclaringType == typeof(CatalogLiveController)
                && context.MethodInfo.Name == nameof(CatalogLiveController.History)
            || context.MethodInfo.DeclaringType == typeof(CatalogShowDiscoveryController)
                && context.MethodInfo.Name == nameof(CatalogShowDiscoveryController.Random)
        )
        {
            return;
        }

        operation.Parameters ??= [];
        operation.Parameters.Add(
            new OpenApiParameter
            {
                Name = "If-None-Match",
                In = ParameterLocation.Header,
                Description = "Revalidate a previously applied response using its ETag.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String },
            }
        );
        operation.Responses["304"] = new OpenApiResponse
        {
            Description = "Not Modified; retain the previously applied response. No body.",
        };
        foreach (var status in new[] { "200", "304" })
        {
            var response = (OpenApiResponse)operation.Responses[status];
            response.Headers ??= new Dictionary<string, IOpenApiHeader>();
            response.Headers["ETag"] = new OpenApiHeader
            {
                Description = "Weak validator for the represented JSON; not an ordered revision.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String },
            };
        }
    }
}
