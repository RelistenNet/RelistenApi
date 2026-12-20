using System.Data;
using System.Threading.Tasks;
using Dapper;
using Relisten.Api.Models;

namespace Relisten.Import;

internal sealed record FlagChange(bool Original, bool Published);

internal sealed record AudioFill(string? Type, FlagChange? Soundboard);

internal sealed record RecordingAudio(string Type, bool Soundboard, AudioFill? Fill)
{
    // The filter means a board feed is part of the recording. A broadcast is
    // classified by its delivery medium. No reading is not evidence against a board.
    public static RecordingAudio Resolve(
        string current,
        bool flag,
        AudioFill? prior,
        PublicationMode typeMode,
        PublicationMode flagMode,
        string? kind,
        bool providerRefreshed = false
    )
    {
        var owned = prior?.Type == current ? prior.Type : null;
        var type = owned == null ? current : "unknown";
        if (typeMode == PublicationMode.Withdraw)
        {
            owned = null;
        }
        else if (typeMode == PublicationMode.Publish && type == "unknown" && kind != null)
        {
            owned = kind;
        }

        var change = prior?.Soundboard;
        if (providerRefreshed && change?.Published == flag)
        {
            change = null;
        }
        var original = change?.Original ?? flag;
        if (flagMode == PublicationMode.Withdraw)
        {
            change = null;
        }
        else if (flagMode == PublicationMode.Publish && kind != null)
        {
            var board = kind is "SBD" or "Matrix";
            change = board == original ? null : new(original, board);
        }
        return new(
            owned ?? type,
            change?.Published ?? original,
            owned == null && change == null ? null : new(owned, change)
        );
    }

    public static async Task<(AudioFill? Fill, bool Changed)> ApplyAsync(
        IDbConnection connection,
        Source source,
        RecordingPolicy policy,
        AudioFill? prior,
        bool providerRefreshed,
        RecordingProposal? proposal
    )
    {
        var typeMode = policy.Mode("RecordingType");
        var flagMode = policy.Mode("Soundboard");
        if (
            prior == null
            && typeMode != PublicationMode.Publish
            && flagMode != PublicationMode.Publish
        )
        {
            return (null, false);
        }
        var next = Resolve(
            source.recording_type,
            source.is_soundboard,
            prior,
            typeMode,
            flagMode,
            proposal?.SupportedType,
            providerRefreshed
        );
        if (next.Type == source.recording_type && next.Soundboard == source.is_soundboard)
        {
            return (next.Fill, false);
        }
        await connection.ExecuteAsync(
            "UPDATE sources SET recording_type=@Type,is_soundboard=@Soundboard WHERE id=@id",
            new
            {
                source.id,
                next.Type,
                next.Soundboard,
            }
        );
        return (next.Fill, true);
    }
}
