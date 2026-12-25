using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Relisten.Identifiers;
using Serilog;

namespace Relisten.Controllers.V4;

internal sealed class ClientKeyMiddleware(
    RequestDelegate next,
    ClientKeyRegistry registry,
    IOptions<ClientKeyOptions> options,
    IDiagnosticContext log
)
{
    public const string Header = "X-Relisten-Client-Key";
    public const string Instructions =
        "Send your client key in X-Relisten-Client-Key. For a free key, email team@relisten.net with your app’s name, what you’re building, how to reach you and a rough traffic estimate if you have one.";

    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        if (!request.Path.StartsWithSegments("/api/v4") || HttpMethods.IsOptions(request.Method))
        {
            await next(context);
            return;
        }

        var policy = options.Value;
        var decision = Identify(request, policy, registry.Current);
        log.Set("client_key_decision", decision);
        log.Set("client_key_enforced", policy.Enforce);
        log.Set("catalog_route", RouteFamily(request.Path));

        if (!policy.Enforce || decision is "accepted" or "legacy")
        {
            await next(context);
            return;
        }

        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        if (decision == "unavailable")
        {
            response.Headers.RetryAfter = "60";
            response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await response.WriteAsJsonAsync(
                new
                {
                    status = 503,
                    title = "Client key registry unavailable",
                    code = "client_keys_unavailable",
                },
                options: null,
                contentType: "application/problem+json"
            );
            return;
        }

        response.Headers.WWWAuthenticate = "ApiKey realm=\"Relisten\"";
        response.StatusCode = StatusCodes.Status401Unauthorized;
        await response.WriteAsJsonAsync(
            new
            {
                status = 401,
                title = "Invalid client key",
                code = "invalid_client_key",
                detail = Instructions,
            },
            options: null,
            contentType: "application/problem+json"
        );
    }

    private string Identify(
        HttpRequest request,
        ClientKeyOptions policy,
        ClientKeySnapshot? snapshot
    )
    {
        if (!request.Headers.TryGetValue(Header, out var values))
        {
            return
                policy.LegacyUntilUtc > DateTimeOffset.UtcNow
                && request.Headers.UserAgent.Count == 1
                && policy.LegacyUserAgents.Contains(
                    request.Headers.UserAgent[0],
                    StringComparer.Ordinal
                )
                ? "legacy"
                : "missing";
        }

        if (values.Count != 1 || values[0] is not { Length: 34 } key)
        {
            return "malformed";
        }

        // Postgres checks every registered TypeID. Only misses need decoding to
        // distinguish bad input from an unknown key or a cold registry.
        if (snapshot is not null && snapshot.Owners.TryGetValue(key, out var owner))
        {
            log.Set("integration_id", owner.IntegrationId);
            log.Set("key_fingerprint", owner.Fingerprint);
            return "accepted";
        }

        if (
            !UuidTypeId.TryParse(key, "api_key", out var id)
            || id.Version != 7
            || id.Variant is < 8 or > 11
        )
        {
            return "malformed";
        }

        return snapshot is null ? "unavailable" : "unknown";
    }

    private static string RouteFamily(PathString path)
    {
        if (path.StartsWithSegments("/api/v4/graphql"))
        {
            return "graphql";
        }

        if (path.StartsWithSegments("/api/v4/live"))
        {
            return "live";
        }

        if (path.StartsWithSegments("/api/v4/catalog/resolve"))
        {
            return "resolve";
        }

        if (path.StartsWithSegments("/api/v4/search"))
        {
            return "search";
        }

        return "rest";
    }
}
