using Microsoft.AspNetCore;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using RelistenUserService.Persistence;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace RelistenUserService.Authentication.OpenIdConnect;

public sealed class RefreshTokenReplayMiddleware(RequestDelegate next)
{
    private const string TokenEndpointPath = "/connect/token";
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(10);

    public async Task InvokeAsync(
        HttpContext context,
        IOpenIddictTokenManager tokenManager,
        IOpenIddictAuthorizationManager authorizationManager,
        AccountsDbContext dbContext,
        RefreshTokenLockProvider refreshTokenLocks,
        TimeProvider timeProvider,
        IHostApplicationLifetime applicationLifetime,
        RefreshRetry retry,
        ILogger<RefreshTokenReplayMiddleware> logger
    )
    {
        var refreshToken = await ReadRefreshTokenAsync(context);
        if (refreshToken is null)
        {
            await next(context);
            return;
        }

        // PostgreSQL serializes the same reference token across replicas. Without this lock,
        // two requests can both validate the active token before either one records redemption.
        using var lockDeadline = CreateDeadline(applicationLifetime);
        await using var refreshTokenLock = await refreshTokenLocks.AcquireAsync(
            refreshToken,
            lockDeadline.Token
        );
        var token = await tokenManager.FindByReferenceIdAsync(refreshToken, lockDeadline.Token);
        var authorizationId = token is null
            ? null
            : await tokenManager.GetAuthorizationIdAsync(token, lockDeadline.Token);
        if (
            token is not null
            && await tokenManager.HasTypeAsync(
                token,
                TokenTypeIdentifiers.RefreshToken,
                lockDeadline.Token
            )
            && await tokenManager.HasStatusAsync(token, Statuses.Redeemed, lockDeadline.Token)
        )
        {
            var redeemed = await tokenManager.GetRedemptionDateAsync(token, lockDeadline.Token);
            if (redeemed is null || redeemed + RefreshRetry.Window <= timeProvider.GetUtcNow())
            {
                await RevokeFamilyAsync(
                    authorizationManager,
                    dbContext,
                    timeProvider,
                    authorizationId,
                    lockDeadline.Token
                );
                logger.LogWarning(
                    "Late refresh token replay for grant {AuthorizationId}",
                    authorizationId
                );
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                context.Response.Headers.CacheControl = "no-store";
                await context.Response.WriteAsJsonAsync(new { error = Errors.InvalidGrant });
                return;
            }

            // OpenIddict still validates the request and TokenController checks the
            // current session. A retry must never perform a second rotation.
            retry.RedeemedAt = redeemed;
        }

        var requestAborted = context.RequestAborted;
        int? status = null;
        using var downstreamDeadline = CreateDeadline(applicationLifetime, requestAborted);
        try
        {
            context.RequestAborted = downstreamDeadline.Token;
            await next(context);
            status = context.Response.StatusCode;
        }
        finally
        {
            context.RequestAborted = requestAborted;
            var client = McpOAuth.FindClient(context.GetOpenIddictServerRequest()?.ClientId);
            logger.LogInformation(
                "OAuth refresh for {Client} grant {AuthorizationId}. Retry={Retry} Status={Status} Error={Error} Aborted={Aborted}",
                client?.ConnectionId ?? "native-or-unknown",
                authorizationId,
                retry.IsRetry,
                status,
                context.GetOpenIddictServerResponse()?.Error,
                downstreamDeadline.IsCancellationRequested
            );
        }
    }

    private static async Task<string?> ReadRefreshTokenAsync(HttpContext context)
    {
        if (!IsTokenEndpoint(context.Request.Path) || !context.Request.HasFormContentType)
        {
            return null;
        }

        // ASP.NET caches the parsed form on HttpRequest, so this does not consume the body
        // before OpenIddict reads the same token request later in the pipeline.
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var refreshToken = form[Parameters.RefreshToken].ToString();
        return
            form[Parameters.GrantType] == GrantTypes.RefreshToken
            && !string.IsNullOrWhiteSpace(refreshToken)
            ? refreshToken
            : null;
    }

    internal static bool IsTokenEndpoint(PathString path) =>
        string.Equals(path.Value, TokenEndpointPath, StringComparison.OrdinalIgnoreCase)
        || string.Equals(path.Value, $"{TokenEndpointPath}/", StringComparison.OrdinalIgnoreCase);

    private static async Task RevokeFamilyAsync(
        IOpenIddictAuthorizationManager authorizationManager,
        AccountsDbContext dbContext,
        TimeProvider timeProvider,
        string? authorizationId,
        CancellationToken cancellationToken
    )
    {
        if (!Guid.TryParse(authorizationId, out var authorizationUuid))
        {
            return;
        }

        await using var transaction = await dbContext.Database.BeginTransactionAsync(
            cancellationToken
        );
        var session = await dbContext.NativeSessions.SingleOrDefaultAsync(
            item => item.AuthorizationId == authorizationUuid,
            cancellationToken
        );
        if (session is not null)
        {
            var now = timeProvider.GetUtcNow();
            session.RevokedAt ??= now;
            session.RevocationReason ??= "refresh_replay";
            session.UpdatedAt = now;
        }

        var authorization = await authorizationManager.FindByIdAsync(
            authorizationId,
            cancellationToken
        );
        if (authorization is not null)
        {
            await authorizationManager.TryRevokeAsync(authorization, cancellationToken);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static CancellationTokenSource CreateDeadline(
        IHostApplicationLifetime applicationLifetime,
        CancellationToken requestAborted = default
    )
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            requestAborted,
            applicationLifetime.ApplicationStopping
        );
        deadline.CancelAfter(OperationTimeout);
        return deadline;
    }
}
