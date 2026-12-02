using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace RelistenUserService.History;

public sealed class PlayHistoryCursorProtector(IDataProtectionProvider provider)
{
    private readonly IDataProtector _protector = provider.CreateProtector(
        "Relisten.UserService.PlayHistoryCursor.v1"
    );

    internal string Protect(UserId userId, string generation, PlayHistoryPosition? position) =>
        _protector.Protect(
            JsonSerializer.Serialize(new PlayHistoryCursor(userId.Value, generation, position))
        );

    internal PlayHistoryCursor? Read(string cursor, UserId userId)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return null;
        }

        try
        {
            var decoded = JsonSerializer.Deserialize<PlayHistoryCursor>(
                _protector.Unprotect(cursor)
            );
            return decoded?.UserId == userId.Value ? decoded : null;
        }
        catch (Exception exception)
            when (exception is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }
}

internal sealed record PlayHistoryCursor(
    string UserId,
    string Generation,
    PlayHistoryPosition? Position
);

// An empty first page uses a null position so any subsequently committed play can follow it.
internal sealed record PlayHistoryPosition(
    long Revision,
    string PlayId,
    DateTimeOffset QualifiedAt
);
