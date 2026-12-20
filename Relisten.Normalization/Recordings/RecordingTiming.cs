using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization.Titles;

namespace Relisten.Normalization.Recordings;

internal static class RecordingTiming
{
    // Two encodings of the same audio may round at either end.
    public static bool SameAudio(int a, int b) => Math.Abs((long)a - b) <= 2;

    // Handwritten times may omit a segue or the crowd between songs.
    public static bool FitsPrintedTime(int seconds, int printed) =>
        Math.Abs((long)seconds - printed) <= Math.Max(8, printed * 0.05);
}
