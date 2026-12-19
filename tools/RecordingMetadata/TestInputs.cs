using Relisten.Normalization.Recordings;

namespace Relisten.RecordingMetadata;

internal static class TestInputs
{
    public static RecordingInput WithHiddenNames(RecordingInput input)
    {
        var codes = TrackCode.FromFiles(input.Files);
        var files = input.Files.Select(
            (f, i) =>
            {
                var code = codes[i];
                // Preserve an existing locator, never invent one from the
                // playback position. Keep encoding pairs recognizable.
                var suffix = f.Name.EndsWith("_vbr.mp3", StringComparison.OrdinalIgnoreCase)
                    ? "_vbr.mp3"
                    : ".mp3";
                var name =
                    code == null
                        ? $"unnamed-{f.Position}-file.mp3"
                        : string.Concat(
                            code.Value.Set is { } set ? $"s{set}" : "",
                            code.Value.Disc is { } disc ? $"d{disc}" : "",
                            $"t{code.Value.Number:00}",
                            suffix
                        );
                return f with
                {
                    Name = name,
                    Title = $"Track {f.Position}",
                    FilenameDate = null,
                    Original = null,
                };
            }
        );
        return input with { Files = files.ToArray() };
    }
}
