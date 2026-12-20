using System;
using System.Security.Cryptography;
using System.Text.Json;

namespace Relisten.Normalization.Recordings;

/// Shared by offline snapshots and live imports. Parser changes do not
/// invalidate a paid answer when the actual structured request is identical.
public static class RecordingRequest
{
    public static string Key(
        string model,
        string instructions,
        string data,
        string schemaName,
        string schemaJson
    ) =>
        Convert.ToHexStringLower(
            SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(
                    new[] { model, instructions, data, schemaName, schemaJson }
                )
            )
        );
}
