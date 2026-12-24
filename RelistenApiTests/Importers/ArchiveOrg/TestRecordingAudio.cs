using System.Collections.Generic;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Relisten.Import;
using Relisten.Normalization.Recordings;
using Relisten.Vendor.ArchiveOrg.Metadata;

namespace RelistenApiTests.Importers.ArchiveOrg;

[TestFixture]
internal class TestRecordingAudio
{
    [Test]
    public void FmBroadcastCountsAsSoundboardAndRetainsItsType()
    {
        var recording = Classified("FM", "FM broadcast");
        RecordingEvidence.Audio(recording).Should().Be(("FM", true));
    }

    [TestCase("SBD + AUD matrix", true)]
    [TestCase("Matrix [FM broadcast + Schoeps MK-4 -> SBM-1 -> D8]", true)]
    [TestCase("4 mic AUD matrix at the SBD", false)]
    [TestCase("Matrix", null)]
    [TestCase("Matrix with Schoeps MK4", null)]
    [TestCase("1st set AUD. 2nd set matrix", null)]
    [TestCase("Matrix: Schoeps MK4 + Neumann KM184", false)]
    [TestCase("Matrix with an SBD patch", null)]
    public void OnlyTheInputsDetermineWhetherAMatrixHasABoard(string quote, bool? board)
    {
        var recording = Classified("Matrix", quote);
        RecordingEvidence.Audio(recording).Should().Be(("Matrix", board));
    }

    [TestCase("FM(SBD)>Sony WM-FX50>Sony D8", "FM")]
    [TestCase("FM/SBD (RTL) > Naim Uniti > RH-09R", "FM")]
    [TestCase("(KSAN) Pre-FM > Reel Master > DAT", "SBD")]
    [TestCase("SBD > FM? > CD", null)]
    [TestCase("SBD > WNCW FM > MP3 stereo stream", null)]
    [TestCase("FM or Pre-FM", null)]
    [TestCase("Soundboard and FM", null)]
    public void OnlyTheCapturePathEstablishesABroadcast(string source, string? expected)
    {
        var result = Publish(source);
        result.Type.Should().Be(expected ?? "unknown");
        result.Soundboard.Should().Be(expected != null);
    }

    [Test]
    public void TheBroadcastPathBeatsTheArchiveIdentifier()
    {
        var input = RecordingInput.PhishIn("show.sbd", "1997-08-17", "") with
        {
            Source = "FM(SBD)>Sony WM-FX50>Sony D8",
        };
        var result = RecordingExtractor.Parse(input);
        RecordingEvidence.Audio(result.Recording, result.Review).Should().Be(("FM", true));
    }

    [TestCase("Source: FOH mix + AKG 483 > Tascam DR680", false, "Matrix")]
    [TestCase("2-Source FM/AUD Matrix\nFM: DAT\nAUD: FOB", false, "Matrix")]
    [TestCase("Source: AUD > DAT\nSet 2: SBD > DAT", false, "SBD")]
    [TestCase(
        "Set I Source: SBD > (possible DAT stage) > Cass/2\nSet II Source: Unknown mics > D5",
        true,
        "SBD"
    )]
    [TestCase("Source: Schoeps > DAT\nSet 1: SBD > DAT for first 10 seconds only", false, "AUD")]
    [TestCase("Source: Schoeps > DAT\nI doubt the second set is SBD", false, "AUD")]
    [TestCase("Source: DAUD/FOB Schoeps mk4 > DAT", true, "AUD")]
    [TestCase("Source: Schoeps > DAT\nPatch source:\nSBD > DAT", true, "AUD")]
    [TestCase("Source: SBD > DAT\nPatch source:\nAUD > DAT", false, "SBD")]
    public void PhishInPublishesTheMainFeeds(string notes, bool tagged, string expected)
    {
        var result = Publish(notes, tagged);
        result.Type.Should().Be(expected);
        result.Soundboard.Should().Be(expected != "AUD");
    }

    [TestCase("SBD > Master Reel", "FM broadcast", "SBD")]
    [TestCase("FM > DAT", "Soundboard mix", "FM")]
    public void ThePathSettlesTwoCachedBoardReadings(string source, string quote, string expected)
    {
        var result = Cached(source, "SBD", "FM", quote);
        result.Should().Be((expected, true));
    }

    [Test]
    public void ASeparateRecordingAfterTheEncoreDoesNotChangeTheMainShow()
    {
        const string source = "SBD > WENT 88.9 FM > Sony WM-FX50 > Sony D8";
        var notes =
            $"Source: {source}\nSet 1:\nSet 2:\n7. E: Contact\n---\nDisco Set\nSource:\n(FOB) AKG 460b";

        Cached(source, "AUD", "FM", source, notes).Should().Be(("FM", true));
        Cached(source, "AUD", "FM", source).Type.Should().BeNull();
    }

    [TestCase("SBD>DAT(99% of the show)", "AUD first minute")]
    [TestCase("Set 1: Audience, Set 2: Soundboard", "AUD")]
    [TestCase("SBD", "source 1(set1/set2 thru Runaway Jim): SBD->DAT")]
    public void AudienceAudioDoesNotDisqualifyABoardRecording(string source, string quote)
    {
        Cached(source, "SBD", "AUD", quote).Should().Be(("SBD", true));
    }

    [TestCase("Set I: SBD > DAT; Set 2: AUD > DAT", "SBD")]
    [TestCase("First set is SBD > DAT\nSecond set is AUD > DAT", "SBD")]
    [TestCase("Set 1: FOH mix > DAT\nSet 2: AUD > DAT", "SBD")]
    [TestCase("Set III: SBD > DAT\nSet 3: (FOB) Schoeps > DAT", "Matrix")]
    public void OnlyOverlappingSetsCanSupplyASurroundMix(string sources, string expected)
    {
        var input = RecordingInput.PhishIn("tape", "1987-07-12", sources);
        var result = RecordingExtractor.Parse(input);
        RecordingEvidence.Audio(SurroundRecording(), result.Review).Should().Be((expected, true));
    }

    [Test]
    public void ReReadAnOldSurroundProposalOnceWhenTheFirstSetCitationIsMissing()
    {
        var recording = SurroundRecording();
        var audience = new Evidence("sheet", 49, "Set 3: (FOB) Schoeps > DAT");
        var conflict = new Conflict("kind", null, "SBD", "AUD", "Different feeds", audience);
        var proposal = new RecordingProposal(
            recording,
            null,
            null,
            [],
            [],
            [],
            [conflict],
            null,
            true
        );
        var cache = new RecordingCache(
            "same",
            JsonSerializer.Serialize(proposal),
            null,
            null,
            false,
            false
        );
        cache.Lookup("same").Should().BeNull();
        RecordingEvidence.Audio(recording, proposal.Review).Type.Should().BeNull();

        var board = new Evidence("sheet", 45, "Set 3: SBD > DAT");
        proposal = proposal with { Review = [conflict with { CurrentEvidence = board }] };
        cache = cache with { Result = JsonSerializer.Serialize(proposal) };
        var saved = cache.Lookup("same")!;
        RecordingEvidence.Audio(saved.Recording, saved.Review).Should().Be(("Matrix", true));
    }

    [Test]
    public void ASurroundMixNeedsTwoFeedsRatherThanARepair()
    {
        var recording = SurroundRecording() with { Source = "Audience microphones" };
        var board = new Evidence("sheet", 2, "SBD > DAT");
        var conflict = new Conflict("kind", null, "AUD", "SBD", "Different feeds", board);
        RecordingEvidence.Audio(recording, [conflict]).Should().Be(("Matrix", true));

        var channels = recording with { Mix = "5.1 LPCM Surround Sound" };
        RecordingEvidence.Audio(channels, [conflict]).Type.Should().BeNull();

        var repaired = recording with { Issues = [new("patch", "SBD for first minute", board)] };
        RecordingEvidence.Audio(repaired, [conflict]).Board.Should().BeNull();
    }

    [Test]
    public void OnlyAnExplicitProviderTagCanSupplyAMissingBadge()
    {
        const string notes = "Listed as DSBD, but it is most likely an FOB";
        Publish(notes, true).Type.Should().Be("SBD");
        Publish(notes, true, archive: true).Type.Should().Be("unknown");
        Publish(notes, true, complete: false).Type.Should().Be("unknown");
    }

    [TestCase("Neumann TLM-170 (just behind FOH mix position) -> Sound Devices 722", "AUD", false)]
    [TestCase("Neumann TLM-170 (FOB between the soundboard and the stage) -> SD 722", "AUD", false)]
    [TestCase("Rightside of the SBD>MK41VS>CMC1K>M2D2>P4", "AUD", false)]
    [TestCase("Left-side of SBD > Schoeps MK4 > DAT", "AUD", false)]
    [TestCase(
        "Ch 1&2: SBD > XLR Ch 3&4: AKG568 AB 7.5 feet Rightside of Soundboard",
        "Matrix",
        true
    )]
    public void ABoardLocationDoesNotSupplyAudio(string path, string expected, bool board)
    {
        var item = new RootObject { metadata = new Metadata { source = path } };
        ProviderRecording.FromArchive(item, [], false, false).Soundboard.Should().Be(board);

        var input = RecordingInput.PhishIn("tape", "2026-07-15", "") with { Source = path };
        var fresh = RecordingExtractor.Parse(input);
        RecordingEvidence.Audio(fresh.Recording, fresh.Review).Should().Be((expected, board));

        var cached = Classified("Matrix", path) with { Source = null };
        RecordingEvidence.Audio(cached).Should().Be((expected, board));
    }

    [Test]
    public void RecoverAnUnclassifiedMicPathWithoutASeparatePositionField()
    {
        var recording = Unclassified(
            "Neumann TLM-170 (behind FOH mix position) > Sound Devices 722"
        );
        RecordingEvidence.Audio(recording).Should().Be(("AUD", false));
    }

    [Test]
    public void AUsbInterfaceIsNotASoundboard()
    {
        const string source = "M-Audio Pulsar II's > Art USBDual Pre > Sony PCM-M10";
        var item = new RootObject { metadata = new Metadata { source = source } };
        ProviderRecording.FromArchive(item, [], false, false).Soundboard.Should().BeFalse();
        item.metadata.identifier = "show.dsbd16";
        ProviderRecording.FromArchive(item, [], false, false).Soundboard.Should().BeTrue();
        var recording = Unclassified(source) with { Position = "9' high, FOB" };
        RecordingEvidence.Audio(recording).Should().Be(("AUD", false));
    }

    private static RecordingDetails SurroundRecording()
    {
        var mix = new Evidence("sheet", 1, "5.1 LPCM Surround Sound Mix");
        return Unclassified(mix.Quote) with
        {
            Mix = mix.Quote,
            Evidence = new Dictionary<string, Evidence> { ["mix"] = mix },
        };
    }

    private static RecordingDetails Classified(string kind, string quote) =>
        Unclassified(quote) with
        {
            Kind = kind,
            Evidence = new Dictionary<string, Evidence> { ["kind"] = new("notes", 1, quote) },
        };

    private static RecordingDetails Unclassified(string source) =>
        new(source, null, null, null, null, null, [], [], new Dictionary<string, Evidence>());

    private static (string? Type, bool? Board) Cached(
        string source,
        string current,
        string proposed,
        string quote,
        string? notes = null
    )
    {
        var conflict = new Conflict(
            "kind",
            null,
            current,
            proposed,
            "Different feeds",
            new("notes", 1, quote)
        );
        return RecordingEvidence.Audio(Unclassified(source), [conflict], notes);
    }

    private static EffectiveRecording Publish(
        string notes,
        bool board = false,
        bool archive = false,
        bool complete = true
    )
    {
        var settings = new ConfigurationManager
        {
            ["PublishRecordingType"] = "true",
            ["PublishSoundboard"] = "true",
        };
        var input = RecordingInput.PhishIn("show", "1997-08-17", notes);
        var proposal = RecordingProposal.From(
            RecordingExtractor.Parse(input),
            null,
            complete,
            input,
            RecordingTitles.TextOnly
        );
        return RecordingEnrichment.Resolve(
            new(new(), board, Playback: archive ? [] : null, Notes: notes),
            proposal,
            new(true, settings)
        );
    }
}
