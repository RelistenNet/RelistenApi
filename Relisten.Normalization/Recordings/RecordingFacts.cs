using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Relisten.Normalization.Venues;

namespace Relisten.Normalization.Recordings;

internal static partial class RecordingFacts
{
    public static IEnumerable<DetailClaim> ReadLabels(RecordingMaterial material)
    {
        foreach (var claim in material.Header)
        {
            yield return claim;
        }

        var lines = material
            .Lines.Where(l => !l.Secondary)
            .Select(l => ReadContinuation(material, l))
            .ToArray();
        foreach (var line in lines)
        {
            foreach (var clause in CreditClauses(line.Text))
            {
                foreach (var fact in ReadLabel(line with { Text = clause }))
                {
                    yield return fact;
                }
            }
        }

        foreach (var claim in CaptureSetup.Read(material, lines))
        {
            var text = claim.Evidence.Quote.ReplaceLineEndings(" ");
            if (claim.Field == "kind" || IsSupported(new Fact(claim.Field, claim.Value, 0), text))
            {
                yield return claim;
            }
        }
    }

    // A single line may describe several jobs. Retain the full original
    // citation, but match each person's name only within their own credit.
    private static IEnumerable<string> CreditClauses(string text)
    {
        var label = Label().Match(text);
        var start = label.Groups["credit"].Success ? label.Groups["text"].Index : 0;
        var offset = 0;
        foreach (Match separator in CreditBoundary().Matches(text, start))
        {
            yield return text[offset..separator.Index];
            offset = separator.Index + separator.Length;
        }

        yield return text[offset..];
    }

    private static IEnumerable<DetailClaim> ReadLabel(RecordingLine line)
    {
        var match = Label().Match(line.Text);
        if (!match.Success && !Patch().IsMatch(line.Text))
        {
            match = EmbeddedCredit().Match(line.Text);
            if (!match.Success)
            {
                match = JointRecording().Match(line.Text);
            }
        }
        if (!match.Success)
        {
            yield break;
        }

        var label = match.Groups["field"].Value.ToLowerInvariant();
        var value = match.Groups["text"].Value.Trim();
        if (Empty().IsMatch(value))
        {
            yield break;
        }

        if (match.Groups["credit"].Success)
        {
            if (ContributorName(value) is not { } name || !IsContributor(name, line.Text))
            {
                yield break;
            }
            foreach (var role in CreditRoles)
            {
                if (
                    CreditsRole(role, label)
                    && IsSupported(new Fact(role, name, line.Id), line.Text)
                )
                {
                    yield return new(role, name, line.Evidence);
                }
            }

            yield break;
        }

        var field = label switch
        {
            "city" => "location",
            "recording info" => "source",
            "transfer info" => SignalChain().IsMatch(value) ? "lineage" : null,
            "location"
            or "mic location"
            or "mic position"
            or "recording location"
            or "mics"
            or "microphones"
            or "mic info"
            or "equipment" => null,
            "transfer" or "transfer/tagged" => SignalChain().IsMatch(value) ? "lineage" : null,
            _ => label,
        };

        if (field != null && IsSupported(new Fact(field, value, line.Id), line.Text))
        {
            yield return new(field, value, line.Evidence);
        }
    }

    // A stand-alone label may introduce a value on the next line. Do
    // not consume a new label, heading or song when the value is blank.
    private static RecordingLine ReadContinuation(RecordingMaterial material, RecordingLine line)
    {
        if (
            !Continuation().IsMatch(line.Text)
            || material.Line(line.Id + 1) is not { } next
            || next.Evidence.Source != line.Evidence.Source
            || next.Evidence.Line - line.Evidence.Line > 2
            || next.Text.Length > 280
            || Label().IsMatch(next.Text)
            || Continuation().IsMatch(next.Text)
            || SheetNotation.HasLocator(next.Text)
            || SectionNotation.HeadingLabel(next.Text) != null
        )
        {
            return line;
        }

        var evidence = line.Evidence with
        {
            Quote = line.Evidence.Quote + "\n" + next.Evidence.Quote,
        };
        return line with { Text = line.Text + " " + next.Text, Evidence = evidence };
    }

    private static readonly string[] CreditRoles = ["taper", "transfer", "mastering", "matrixBy"];

    // Keep the printed alias or group name. Stop before a second role,
    // contact information or a description of the microphone position.
    private static string CleanCredit(string value)
    {
        var suffix = CreditSuffix().Match(value);
        var name = suffix.Success ? value[..suffix.Index] : value;
        name = CreditPreamble().Replace(name, "");
        return ContactSuffix().Replace(name, "").TrimEnd(' ', ',', '-');
    }

    // Validate the original answer against the cited line before stripping
    // dates or role labels. Retain the quote even if the name was shortened.
    public static DetailClaim? ReadModel(RecordingMaterial material, Fact fact)
    {
        if (material.Line(fact.Line) is not { } line || !SupportsReading(material, fact, line))
        {
            return null;
        }

        var value = fact.Value.Trim();
        if (CreditRoles.Contains(fact.Field))
        {
            if (ContributorName(value) is not { } credit || !IsContributor(credit, line.Text))
            {
                return null;
            }

            value = credit;
        }

        if (
            fact.Field is "patch" or "defect"
            && line.Text.Length <= 280
            && !line.Text.Contains("[removed]")
        )
        {
            // "Left channel drop" can omit "fixed from the right channel".
            value = line.Text;
        }

        return new(fact.Field, value, line.Evidence);
    }

    // "Mastering: software" and "Transfer: recorder" are common. The
    // role label alone cannot turn a process or signal path into a person.
    private static string? ContributorName(string value) =>
        CreditName(CreditSuffixDate().Replace(CreditPrefix().Replace(value, ""), "").Trim());

    private static bool IsContributor(string name, string clause) =>
        name.Any(char.IsLetter)
        && !name.Contains('?')
        && !UncertainCredit().IsMatch(clause)
        && !ProcessCredit().IsMatch(name)
        && !CaptureSetup.IsGearOrProcess(name);

    private static bool CreditsInputMix(string clause, string name)
    {
        // An input and the final blend can have different engineers.
        // "Alex SBD mix > matrix mix by Jamie" credits Jamie alone here.
        var index = clause.IndexOf(name, StringComparison.OrdinalIgnoreCase);
        return index >= 0 && InputMix().IsMatch(clause[(index + name.Length)..]);
    }

    // A quotation proves the words exist. A numbered song title alone
    // cannot also establish a venue, a recording problem or a mic location.
    private static bool SupportsReading(RecordingMaterial material, Fact fact, RecordingLine line)
    {
        if (line.Secondary || !IsSupported(fact, line.Text))
        {
            return false;
        }

        if (
            fact.Field is "kind" or "position" or "equipment" or "mix" or "source"
            && CaptureSetup.InOtherSource(material, line)
        )
        {
            return false;
        }

        if (
            fact.Field is "source" or "lineage"
            && !line.Text.Contains(fact.Value, StringComparison.OrdinalIgnoreCase)
        )
        {
            return false;
        }
        switch (fact.Field)
        {
            case "venue":
            case "location":
                if (
                    Label().Match(line.Text).Groups["field"].Value.ToLowerInvariant()
                    is "venue"
                        or "city"
                        or "location"
                )
                {
                    return true;
                }
                if (
                    fact.Field == "venue"
                    && !ConcertHeader.IsVenue(fact.Value, material.Input.Artist)
                )
                {
                    return false;
                }

                // Ignore padding at the top of a file. A numbered street or
                // venue (40 Watt Club) need not be a printed track number.
                var earlier = material.Line(line.Id - 8);
                if (
                    earlier?.Evidence.Source == line.Evidence.Source
                    && !ConcertBilling().IsMatch(line.Text)
                )
                {
                    return false;
                }

                if (SheetNotation.ExplicitLocator(line.Text) is { } row)
                {
                    foreach (var offset in new[] { -1, 1 })
                    {
                        var near = material.Line(line.Id + offset);
                        if (
                            near?.Evidence.Source == line.Evidence.Source
                            && SheetNotation.ExplicitLocator(near.Text)?.Number
                                == row.Number + offset
                        )
                        {
                            return false;
                        }
                    }
                }
                return true;

            case "position":
                return CaptureSetup.SupportsPosition(line.Text, fact.Value);
            case "equipment":
                return CaptureSetup.SupportsEquipment(line.Text, fact.Value);
            case "patch":
                return RecordingSignal.IsRepair(line.Text) || Splice().IsMatch(line.Text);
            case "defect":
                // Ordinary edits and "no flaws" disclaimers can share a line
                // with a real fault. Look for the fault in what remains.
                return RecordingProblem().IsMatch(RoutineProcessing().Replace(line.Text, " "));
            case "source":
                return RecordingSignal.Kind(fact.Value) != null
                    || CaptureHardware.HasEquipment(fact.Value)
                    || RecordedMedium().IsMatch(fact.Value);
            case "lineage":
                return CaptureSetup.HasTransfer(fact.Value) && !Patch().IsMatch(line.Text);
            case "mix":
                return !SheetNotation.HasLocator(line.Text)
                    || SignalChain().IsMatch(line.Text)
                    || Label().IsMatch(line.Text);
            default:
                return true;
        }
    }

    private static bool IsSupported(Fact fact, string line)
    {
        var value = fact.Value.Trim();
        if (
            Empty().IsMatch(value)
            || value.Length is 0 or > 280
            || value.Contains("[removed]")
            || value.Contains('@')
                && (
                    fact.Field switch
                    {
                        "equipment" or "position" => Contact().IsMatch(value),
                        "source" or "lineage" => SampleRate().Replace(value, "").Contains('@'),
                        _ => true,
                    }
                )
            || value.Contains('\n')
            || value.Contains('\r')
        )
        {
            return false;
        }

        if (fact.Field == "kind")
        {
            return !Patch().IsMatch(line)
                && !Label()
                    .Match(line)
                    .Groups["field"]
                    .Value.EndsWith("location", StringComparison.OrdinalIgnoreCase)
                && RecordingSignal.SupportsCitation(line, value);
        }

        if (!EvidenceText.ContainsWords(line, value))
        {
            return false;
        }

        return fact.Field switch
        {
            "taper" or "transfer" or "mastering" or "matrixBy" => value.Length <= 90
                && value.Any(char.IsLetter)
                && !NonCredit().IsMatch(value)
                && CreditClauses(line)
                    .Any(clause =>
                        EvidenceText.ContainsWords(clause, value)
                        && (!Patch().IsMatch(clause) || PrimaryCredit(clause, value))
                        && CreditsRole(fact.Field, clause)
                        && (fact.Field != "mastering" || !NamesSoftware(clause, value))
                        && (fact.Field != "matrixBy" || !CreditsInputMix(clause, value))
                    ),
            "venue" => value.Length <= 130
                && VenueNormalizer.Key(value) != null
                && !value.Contains('>'),
            "location" => value.Length <= 130
                && VenueNormalizer.ParseLocation(value) != null
                && !value.Contains('>'),
            "mix" => RecordingSignal.IsMix(value),
            "patch" => !FeedPatch().IsMatch(line)
                && (RecordingSignal.IsLocatedRepair(line) || !PatchThanks().IsMatch(line)),
            "equipment" or "source" or "lineage" or "position" or "defect" => true,
            _ => false,
        };
    }

    private static bool NamesSoftware(string clause, string name)
    {
        var index = clause.IndexOf(name, StringComparison.OrdinalIgnoreCase);
        return index > 0 && SoftwareIntro().IsMatch(clause[..index]);
    }

    private static string? CreditName(string? value)
    {
        var name = value == null ? null : CleanCredit(value);
        return
            string.IsNullOrWhiteSpace(name)
            || Empty().IsMatch(name)
            || UnknownCredit().IsMatch(name)
            ? null
            : name;
    }

    // Keep the readings that lose a tie or duplicate the tag. Looking at the
    // resolved output alone cannot distinguish agreement from a copied field.
    public static FieldReading[] CompareFields(
        RecordingInput input,
        IReadOnlyList<DetailClaim> facts
    )
    {
        return facts
            .Distinct()
            .Select(fact =>
            {
                var tag = fact.Field switch
                {
                    "venue" => input.Venue,
                    "location" => input.Location,
                    "taper" => CreditName(input.Taper),
                    "transfer" => CreditName(input.Transferer),
                    "source" => input.Source,
                    "lineage" => input.Lineage,
                    _ => null,
                };
                bool? matches = null;
                if (
                    !string.IsNullOrWhiteSpace(tag)
                    && !Empty().IsMatch(tag)
                    && fact.Evidence.Source != "metadata.venue"
                )
                {
                    matches = fact.Field is "venue" or "location"
                        ? ConcertHeader.Agrees(fact.Field, tag, fact.Value)
                        : tag.Equals(fact.Value, StringComparison.OrdinalIgnoreCase);
                }

                return new FieldReading(fact.Field, fact.Value, fact.Evidence, matches);
            })
            .ToArray();
    }

    public static (string? Venue, string? Location, RecordingDetails Recording) Resolve(
        RecordingMaterial material,
        List<DetailClaim> facts,
        List<Conflict> review
    )
    {
        var input = material.Input;
        var evidence = new Dictionary<string, Evidence>();
        var credits = new List<Credit>();
        var issues = new List<RecordingIssue>();

        string? Read(string field, string? existing = null)
        {
            var value = existing != null && !Empty().IsMatch(existing) ? existing : null;
            // A venue tag can supply a missing city. Keep the original venue
            // intact until venue normalization decides how to display it.
            // A title like "Live at Wanee" often names the festival.
            // Prefer the physical site given in the actual notes.
            foreach (
                var fact in facts
                    .Where(f => f.Field == field)
                    .OrderBy(f => f.Evidence.Source == "metadata.title")
                    .ThenBy(f => field == "mix" && RecordingSignal.GenericMix(f.Value))
            )
            {
                if (value == null)
                {
                    value = fact.Value;
                    evidence.Add(field, fact.Evidence);
                }
                else if (
                    field is "venue" or "location"
                    && !ConcertHeader.Agrees(field, value, fact.Value)
                )
                {
                    review.Add(
                        new(
                            field,
                            null,
                            value,
                            fact.Value,
                            "The recording has conflicting place information.",
                            fact.Evidence
                        )
                    );
                }
            }

            return value;
        }

        void AddCredit(string role, string? name, Evidence? source)
        {
            name = CreditName(name);
            if (name == null)
            {
                return;
            }

            // A populated role belongs to archive.org. "Tony D" in the notes
            // doesn't establish a second taper alongside "Tony DeStefanis".
            // For an empty role, keep multiple people named in the notes.
            if (
                credits.Any(c =>
                    c.Role == role
                    && (c.Evidence == null || EvidenceText.ContainsWords(c.Name, name))
                )
            )
            {
                return;
            }

            credits.Add(new(role, name, source));
        }

        AddCredit("taper", input.Taper, null);
        AddCredit("transfer", input.Transferer, null);
        foreach (var fact in facts.DistinctBy(f => (f.Field, f.Value)))
        {
            if (fact.Field is "taper" or "transfer" or "mastering" or "matrixBy")
            {
                AddCredit(fact.Field, fact.Value, fact.Evidence);
            }
            if (fact.Field is "patch" or "defect")
            {
                issues.Add(new(fact.Field, fact.Value, fact.Evidence));
            }
        }

        var kind = RecordingSignal.Resolve(material, facts, evidence, review);

        return (
            Read("venue", input.Venue),
            Read("location", input.Location),
            new(
                Read("source", input.Source),
                Read("lineage", input.Lineage),
                kind,
                Read("mix"),
                Read("equipment"),
                Read("position"),
                credits,
                issues,
                evidence
            )
        );
    }

    private static bool PrimaryCredit(string line, string name)
    {
        var label = Label().Match(line);
        return label.Groups["credit"].Success && CleanCredit(label.Groups["text"].Value) == name;
    }

    private static bool CreditsRole(string role, string line) =>
        role switch
        {
            "taper" => Taper().IsMatch(line),
            "transfer" => Transfer().IsMatch(line),
            "mastering" => Mastering().IsMatch(line),
            "matrixBy" => Matrix().IsMatch(line),
            _ => false,
        };

    [GeneratedRegex(
        @"\b(?:taper[s]?|tap(?:ing|ed)|record(?:ed|ing)|captured|recordist|recording engineer)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Taper();

    [GeneratedRegex(
        @"\b(?:transfer(?:r?ed|r?er|s)?|digitized|transferred)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Transfer();

    [GeneratedRegex(@"\b(?:re)?master(?:ing|ed)\b", IgnoreCase, RecordingText.MatchTimeoutMs)]
    private static partial Regex Mastering();

    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(
        @"^\s*(?<field>venue|city|mic location|mic position|recording location|location|mics|microphones|mic info|equipment|source|recording info|lineage|transfer info|transfer/tagged|transfer|mix|patch|(?<credit>taper|recordist|transferrer|(?:taped|captured|recorded|transferred|transfer|mastered|matrix|mixed)(?:[ ,/&]+(?:and |& )?(?:recorded|taped|transfer(?:r?ed)?|mastered|mixed|processed|edit(?:ed)?|upload(?:ed)?|produced|seeded|tracked|flac'd)){0,6}\s+by(?:\s*/\s*FOH Sound By)?))\s*(?::|-|(?<= by)\s)\s*(?<text>.+)$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Label();

    [GeneratedRegex(
        @"[.;,]\s*(?=(?:(?:special )?thanks\b|(?:taper|recordist|patch|transfer|mastering)\s*[:\-]|(?:recorded|taped|captured|transferr?ed|mastered|mixed|seeded|uploaded|patched)(?: and \w+)? by\b))",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex CreditBoundary();

    // Some transfer notes credit the recordist at the end of a signal
    // chain. Keep the role explicit and stop at the next technical label.
    [GeneratedRegex(
        @"\b(?<field>(?<credit>taped by|recorded by))[: ]+\s*(?<text>[\p{L}][\p{L}’'& .\-]{1,65}?)(?=;|,\s+(?:tape|transfer|master|mixed|tracked|seeded)\b|\s+(?:re)?master(?:ed|ing)?\s*:|\s+transfer\s*:|$)",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex EmbeddedCredit();

    // Without "by", only accept two full names in an explicit joint credit.
    [GeneratedRegex(
        @"^(?<field>(?<credit>Recorded|Taped)) (?<text>\p{Lu}[\p{L}’'-]+ \p{Lu}[\p{L}’'-]+ (?:and|&) \p{Lu}[\p{L}’'-]+ \p{Lu}[\p{L}’'-]+)$",
        RegexOptions.None,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex JointRecording();

    [GeneratedRegex(
        @"^(?:(?:recording info|source|lineage|transfer(?: info|/tagged)?|mics|taper|recordist)\s*:|(?:recorded|taped|captured|transferred|mastered)(?: (?:and|&) (?:transferr?ed|produced|mastered|taped))? by\s*:?)$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Continuation();

    [GeneratedRegex(
        @"^(?:(?:show['’]s |the )?promoter\s*[-:]\s*|(?:(?:recorded|taped) )?by\s+)",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex CreditPreamble();

    [GeneratedRegex(
        @"\s*(?:
            ,\s*(?:please\b|patch(?:ed)?\ by|who\b|\d+(?:st|nd|rd|th)\ gen\b|
                (?=[^,]{0,48}\b(?:mics?|microphones?|preamp|recorder|ots)\b))
            |\s+\(patched\ (?:out|from)\b
            |\s+from\ (?:original\ master|front\ row)\b
            |\s+who\ (?:supplied|provided)\b
            |\s+w/\s+[^,]{1,40}\brig\b
            |\s+(?:fob\s+)?section\s+\d
            |\s+patcher\s*:
            |\s+(?:about\ |from\ )?\d+(?:st|nd|rd|th)?\s+(?:rows?|feet|ft)\b
            |\.\s+(?:(?:seeded|transferred|mastered|recorded)\ by|please)\b
            |;\s+(?:alt(?:ernate)?\ )?(?:flac|shn|copy|seeded)\b
            |\s+\(team\ [^)]+\)(?=\s*;|$)
            |\s+with\b(?!\ team\b)
            |,\s*(?:official\s+)?taper(?:s|\x27s)?\s+section\b|\s+\(RIP\)
            |\s+\([^)]*\b(?:did\ not|was\ not|could\ not)\b
            |\s+\#\w+)",
        IgnoreCase | RegexOptions.IgnorePatternWhitespace,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex CreditSuffix();

    [GeneratedRegex(
        @"\blive at\b|\b\d{1,4}[./-]\d{1,2}[./-]\d{1,4}\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex ConcertBilling();

    [GeneratedRegex(
        @"\b(?:cut|flip|gap|drop|miss|glitch|pop|skip|clip|static|crackl|noise|noisy|hiss|hum|buzz|distort|saturat|overload|muffl|level|low|loud|fail|issue|problem|error|defect|flaw|damage|bump|kick|incomplete|truncat|fade|repair|fix|replace|remov|splice|paste|insert|mono|channel|silence|blank|inaudible|partial|wind|interferen|interrupt|artifact|unbalanc|loss|lost|absent|sync|adjust|reduc|offset|audible|signal|speed|pitche?d|warbl|stop|batter|suffer|talker|clap|scream|whistl|chatte)\w*\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex RecordingProblem();

    [GeneratedRegex(
        @">|→|\b(?:DAT|CDR?|FLAC|wav|cassette|reel|SD card)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex SignalChain();

    [GeneratedRegex(
        @"\b(?:analog cassette|master (?:reel|cassette|DAT)|radio (?:station|broadcast)|(?:iPhone|phone) recording)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex RecordedMedium();

    [GeneratedRegex(
        @"@\s*\d+(?:\.\d+)?\s*(?:k?hz|k|bit)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex SampleRate();

    [GeneratedRegex(
        @"[\s(\[<\-]*\[removed\][\s.)\]>]*(?:\s*-\s*www\..+)?$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex ContactSuffix();

    [GeneratedRegex(
        @"^(?:unknown(?: venue| location)?|none|n/?a|tbd|\?+|-+|\[removed\])$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Empty();

    [GeneratedRegex(@"\b(?:mtx|matrix)\b", IgnoreCase, RecordingText.MatchTimeoutMs)]
    private static partial Regex Matrix();

    [GeneratedRegex(
        @"[<>]|(?:\b(?:thanks?|https?|www|lineage|source|using|location)\b)",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex NonCredit();

    [GeneratedRegex(
        @"^(?:(?:an?|the)\s+)?(?:unknown(?:transfer)?|unidentified|not known|not listed|unspecified)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex UnknownCredit();

    [GeneratedRegex(
        @"^\b(?:.{0,44}\b(?:transfer\w*|(?:re)?master\w*|edit\w*|taped|recorded|mixed)\b.{0,30}?\bby\s*[: -]*|(?:taper|transfer|mastering)\s*:\s*)",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex CreditPrefix();

    [GeneratedRegex(
        @"\s+[,(\[]?(?:\d{1,2}[./-](?:\d{1,2}[./-])?|(?:spring|summer|fall|autumn|winter|Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)\w*\s+)(?:\d{2}|\d{4})[.)\]]?$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex CreditSuffixDate();

    [GeneratedRegex(
        @"^\s*(?:['’]s\s*)?(?:(?:foh|house)\s+)?(?:sbd|soundboard|house)\s+mix\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex InputMix();

    [GeneratedRegex(
        @"\b(?:re)?master(?:ing|ed)\s+(?:in|using|with)\s+$",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex SoftwareIntro();

    [GeneratedRegex(
        @"\b(?:unknown|(?:re)?master(?:ing|ed)|analog|digital(?:ly)?|software|flac|cd-?r?|DAT|cassette|wav|recording|tracking|computer|via|usb|normalization|eqs?|loudness|tweaks?|compression|limiting|dynamics|made from|personal copy|bit mapping|(?:16|24|32)(?:[ -]?bit|/\d{2,3}k?))\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex ProcessCredit();

    [GeneratedRegex(
        @"\b(?:most likely|probably|unconfirmed|possibly|suspect|don['’]t (?:remember|know))\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex UncertainCredit();

    [GeneratedRegex(
        @"\b(?:patched (?:out|into)|patch (?:bay|by|taped by|master)|board patch from|(?:digital|analog) patch (?:to|from|into))\b|\bpatch from\b[^>]*\brig\s*>",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex FeedPatch();

    [GeneratedRegex(
        @"\b(?:thanks?|thank you|provided|providing|foh|engineer)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex PatchThanks();

    [GeneratedRegex(
        @"\b(?:splice[ds]?|replaced|supplies)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Splice();

    [GeneratedRegex(
        @"^[-\s]*(?:dc offset|level boost|(?:edits?|click|pop|fades?|level adjustments?)(?:[ /,&]+(?:edits?|click|pop|fades?|level adjustments?))*[ .]*$)"
            + @"|\b(?:no (?:known |audible )?(?:flaws?|issues?|problems?|defects?|errors?|cuts?|dropouts?)|(?:gain|level) adjustments?|mixed (?:in|to) mono|clipped to)\b"
            + @"|\bcrowd noise\b[^.]{0,100}\b(?:edited out|removed)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex RoutineProcessing();

    [GeneratedRegex(@"\S+@[\w-]+\.[a-z]{2,}\b", IgnoreCase, RecordingText.MatchTimeoutMs)]
    private static partial Regex Contact();

    [GeneratedRegex(
        @"\b(?:patch(?:ed|es)?|filler|alternate source)\b",
        IgnoreCase,
        RecordingText.MatchTimeoutMs
    )]
    private static partial Regex Patch();
}
