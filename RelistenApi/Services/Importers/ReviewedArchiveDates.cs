using System;
using System.Collections.Generic;

namespace Relisten.Import;

/// <summary>Recording-specific corrections shared by discovery, import and recording notes.</summary>
internal static class ReviewedArchiveDates
{
    // Match the observed Archive value too, so a later correction upstream wins.
    // See docs/ingestion/nyctaper.md for the evidence behind these dates.
    private static readonly Dictionary<string, (string? Observed, string ShowDate)> Corrections =
        new(StringComparer.Ordinal)
        {
            ["AnimalCollective2009-01-21.nyctaper"] = ("2008-01-21", "2009-01-21"),
            ["Bell2008-06-21.matrix.nyctaper"] = ("2000-06-21", "2008-06-21"),
            ["DougShaw20230114.mtx.kliked"] = ("2002-01-14", "2023-01-14"),
            ["Fiasco2008-06-21.matrix.nyctaper"] = ("2006-06-21", "2008-06-21"),
            ["Mmew2009-08-26.dpa.acidjacknyctaper"] = ("2000-08-26", "2009-08-26"),
            ["Rings2008-01-20"] = ("2008-01-22", "2008-01-20"),
            ["TheVandelles2010-02-26.acidjack"] = ("2010-02-21", "2010-02-26"),
            ["TheseArePowers2009-01-23.nyctaper"] = (null, "2009-01-23"),
            ["WildBeasts2010-02-28.acidjack"] = ("2010-02-18", "2010-02-28"),
            ["anamanaguchi-2011-01-06.nyctaper"] = ("2010-01-06", "2011-01-06"),
            ["batc2010-10-10.acidjack"] = ("2010-10-10", "2010-10-21"),
            ["british-sea-power-2011-03-21.nyctaper"] = ("2011-03-11", "2011-03-21"),
            ["commonprayer2010-10-10.acidjack"] = ("2010-10-10", "2010-10-21"),
            ["courtesy-tier-2010-07-10.nyctaper"] = ("2010-10", "2010-07-10"),
            ["creepoid2016-01-14transpecos-10"] = ("2016-01-16", "2016-01-14"),
            ["dean-wareham-2011-01-13.nyctaper"] = ("2010-01-13", "2011-01-13"),
            ["dinosaur-feathers-2010-05-15.nyctaper"] = ("2010-05-10", "2010-05-15"),
            ["implodes2011-08-10.acidjack"] = ("2011-08-11", "2011-08-10"),
            ["jeff-2010-06-13.nyctaper"] = (null, "2010-06-13"),
            ["julianlynch2011-01-07mhow_acidjack-07"] = ("2010-01-07", "2011-01-07"),
            ["shilpa-ray-2011-01-21.nyctaper"] = ("2010-01-21", "2011-01-21"),
            ["stotrh-2026-06-02.kliked"] = ("2010-06-02", "2026-06-02"),
            ["umansions-2009-12-15.nyctaper"] = (null, "2009-12-15"),
            ["wyeoak2011-01-27.acidjack"] = ("2010-01-27", "2011-01-27"),
            ["yellowostrich2011-01-04.acidjack"] = ("2010-01-04", "2011-01-04"),
        };

    public static string? For(string? identifier, string? date)
    {
        if (identifier == null || !Corrections.TryGetValue(identifier, out var correction))
        {
            return null;
        }

        // Archive search expands a month-only date to midnight on its first day.
        var observed = correction.Observed;
        if (date == observed)
        {
            return correction.ShowDate;
        }

        if (observed == null || date == null)
        {
            return null;
        }

        var day = observed.Length == 7 ? observed + "-01" : observed;
        return date == day + "T00:00:00Z" ? correction.ShowDate : null;
    }
}
