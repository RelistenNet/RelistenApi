namespace RelistenUserService.Authentication.Browser;

/// <summary>
/// Defines segment-safe routes that browser hosts and origin reconstruction may reach.
/// This list does not authorize a request. Endpoint policies and capabilities remain authoritative.
/// </summary>
public static class BrowserRouteBoundary
{
    internal static readonly PathString UserApiPrefix = new("/api/user");

    // The gateway forwards the whole namespace. Resolve only reviewed resources
    // before cache, host and session checks so every layer sees the same route.
    // CSRF already has a browser-only route at its full path.
    internal static Task RouteUserApi(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        if (
            !request.Path.StartsWithSegments(UserApiPrefix, out var resource)
            || IsCsrfPath(request.Path)
        )
        {
            return next(context);
        }

        if (!IsSharedResourcePath(resource))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        request.PathBase += UserApiPrefix;
        request.Path = resource;
        return next(context);
    }

    public static bool CanRelay(PathString path) =>
        IsSessionLifecyclePath(path) || IsCsrfPath(path) || IsSharedResourcePath(path);

    public static bool IsSharedResourcePath(PathString path) =>
        path == "/v1/me"
        // A web session may delete its account (AccountDeletionPolicy); connected
        // clients and Sonos stay off this list, native-only.
        || path == "/v1/account-deletions"
        || path == "/v1/search"
        || path == "/v1/history/plays:batch"
        || IsLibraryPath(path)
        || IsPlaylistPath(path)
        || IsPublicPlaylistPath(path);

    internal static bool IsPublicPlaylistPath(PathString path) =>
        path.StartsWithSegments("/v1/public-playlists");

    public static bool IsPlaylistPath(PathString path) => path.StartsWithSegments("/v1/playlists");

    public static bool IsLibraryPath(PathString path) => path.StartsWithSegments("/v1/library");

    public static bool IsSessionLifecyclePath(PathString path) =>
        path.StartsWithSegments("/auth/session");

    public static bool IsCsrfPath(PathString path) => path == "/api/user/v1/csrf";
}
