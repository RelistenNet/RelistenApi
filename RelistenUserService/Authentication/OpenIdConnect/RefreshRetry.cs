using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using RelistenUserService.Persistence;

namespace RelistenUserService.Authentication.OpenIdConnect;

// One receipt per authorization, shared across replicas. Replacing it on every rotation
// prevents an old request from following the chain to a newer refresh token.
public sealed class RefreshRetry(
    AccountsDbContext database,
    IDataProtectionProvider protection,
    TimeProvider clock
)
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    public DateTimeOffset? RedeemedAt { get; set; }
    public bool IsRetry => RedeemedAt.HasValue;

    public async Task SaveAsync(
        Guid authorizationId,
        OpenIddictRequest request,
        OpenIddictResponse response,
        CancellationToken cancellationToken
    )
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(response);
        var encrypted = Protector(request).Protect(bytes, Window);
        await database.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO identity.refresh_retries (authorization_id, protected_response)
            VALUES ({authorizationId}, {encrypted})
            ON CONFLICT (authorization_id) DO UPDATE SET protected_response = EXCLUDED.protected_response
            """,
            cancellationToken
        );
    }

    public async Task<JsonObject?> ReadAsync(
        Guid authorizationId,
        OpenIddictRequest request,
        CancellationToken cancellationToken
    )
    {
        var encrypted = await database
            .Database.SqlQuery<byte[]>(
                $"""
                SELECT protected_response AS "Value" FROM identity.refresh_retries
                WHERE authorization_id = {authorizationId}
                """
            )
            .SingleOrDefaultAsync(cancellationToken);
        if (encrypted is null)
        {
            return null;
        }

        try
        {
            var bytes = Protector(request).Unprotect(encrypted, out _);
            var response = JsonSerializer.Deserialize<JsonObject>(bytes)!;
            // expires_in is relative to receipt. Keep the original access token's deadline.
            if (response["expires_in"] is JsonValue lifetime && RedeemedAt is { } redeemed)
            {
                var elapsed = Math.Ceiling((clock.GetUtcNow() - redeemed).TotalSeconds);
                response["expires_in"] = Math.Max(
                    0,
                    lifetime.GetValue<int>() - (int)Math.Max(0, elapsed)
                );
            }

            return response;
        }
        catch (CryptographicException)
        {
            // Expired, superseded or a different request (including resource or scope).
            return null;
        }
    }

    private ITimeLimitedDataProtector Protector(OpenIddictRequest request)
    {
        // OpenIddictParameter requires its own writer. Serializing key/value pairs
        // directly can drop parameter values, including the original refresh token.
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (
                var parameter in request
                    .GetParameters()
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            )
            {
                writer.WritePropertyName(parameter.Key);
                parameter.Value.WriteTo(writer);
            }
            writer.WriteEndObject();
        }

        var digest = SHA256.HashData(buffer.ToArray());
        return protection
            .CreateProtector("Relisten.RefreshRetry.v1", Convert.ToHexString(digest))
            .ToTimeLimitedDataProtector();
    }
}
