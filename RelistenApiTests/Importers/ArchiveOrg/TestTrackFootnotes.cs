using FluentAssertions;
using NUnit.Framework;
using Relisten.Api.Models;
using Relisten.Import;

namespace RelistenApiTests.Importers.ArchiveOrg;

[TestFixture]
internal class TestTrackFootnotes
{
    [Test]
    public void UTF16OffsetsDistinguishRepeatedNamesAndLiteralPunctuation()
    {
        const string title = "🎸 Samson & Delilah @ -> Jam @@ -> Samson & Delilah @";
        var reader = new TrackFootnotes(null, title + "\n@ With a guest\n@@ First time played", []);
        reader
            .Read([(1, title)])
            .Single()
            .Should()
            .Equal(
                new TrackFootnote("@", "With a guest", title.IndexOf('@'), 1),
                new TrackFootnote(
                    "@@",
                    "First time played",
                    title.IndexOf("@@", System.StringComparison.Ordinal),
                    2
                ),
                new TrackFootnote("@", "With a guest", title.LastIndexOf('@'), 1)
            );
    }

    [Test]
    public void KeepEachReferenceWhenOneDefinitionIsAmbiguous()
    {
        const string title = "Golden Age [1][3]>";
        var reader = new TrackFootnotes(
            title + "\n[1] Trey on mini drum kit",
            "[3] No Quarter tease\n[3] Dixie tease",
            []
        );
        reader
            .Read([(1, title)])
            .Single()
            .Should()
            .Equal(
                new TrackFootnote("[1]", "Trey on mini drum kit", 11, 3),
                new TrackFootnote("[3]", null, 14, 3)
            );
    }

    [Test]
    public void DoNotPublishAnIncompleteCreditOrAClosingMarker()
    {
        const string title = "Shine On * **";
        var reader = new TrackFootnotes(
            title
                + "\n* Featuring guest vocalists:\nJane and Sam\n** Played through the\n audience **",
            null,
            []
        );
        reader
            .Read([(1, title)])
            .Single()
            .Select(n => n.Text)
            .Should()
            .Equal(null, "Played through the audience");
    }

    [Test]
    public void KeepSheetOrderForTwoNotesAtTheSameInsertionPoint()
    {
        var reader = new TrackFootnotes(
            "<div>07 Shine Your Blues^*</div><div>^=w/ Leftover Salmon</div><div>* Debut</div>",
            null,
            []
        );
        reader
            .Read([(7, "Shine Your Blues")])
            .Single()
            .Should()
            .Equal(
                new TrackFootnote("^", "w/ Leftover Salmon", 16, 0),
                new TrackFootnote("*", "Debut", 16, 0)
            );
        reader
            .Read([(7, "Shine Your Blues *")])
            .Single()
            .Should()
            .Equal(
                new TrackFootnote("^", "w/ Leftover Salmon", 16, 0),
                new TrackFootnote("*", "Debut", 17, 1)
            );
        reader
            .Read([(7, "Shine Your Blues"), (8, "Shine Your Blues >")])
            .SelectMany(x => x)
            .Should()
            .BeEmpty();
    }

    [Test]
    public void DoNotCombineDifferentRunsOfTheSameSymbol()
    {
        var reader = new TrackFootnotes(
            "Feel The Pressure** [1][2]\n** Dream Weaver tease\n[1] Solo\n[2] Debut",
            null,
            []
        );
        reader
            .Read([(1, "Feel The Pressure* [1]")])
            .Single()
            .Should()
            .Equal(
                new TrackFootnote("[2]", "Debut", 17, 0),
                new TrackFootnote("[1]", "Solo", 19, 3)
            );
    }

    [Test]
    public void StandaloneEqualsCanBeACreditButAnArrowCannot()
    {
        const string title = "Watson Blues= => Soldier's Joy=";
        var reader = new TrackFootnotes(title + "\n= with Wyatt Ellis", null, []);
        reader
            .Read([(1, title)])
            .Single()
            .Select(n => n.Start)
            .Should()
            .Equal(12, title.Length - 1);
    }

    [Test]
    public void InsertAfterLiteralPunctuationAndIgnoreSheetTimings()
    {
        var reader = new TrackFootnotes(
            "01. Slipknot! @ -> [03:00]\n02. Jam in F#\n@ With Trey\n# With Mike",
            null,
            []
        );
        var notes = reader.Read([(1, "Slipknot! ->"), (2, "Jam in F")]);
        notes[0].Should().Equal(new TrackFootnote("@", "With Trey", 9, 0));
        notes[1].Should().BeEmpty();
    }

    [TestCase("Slipknot! ~> Jam in F#")]
    [TestCase("Song #2 > 100%")]
    [TestCase("*crowd*")]
    [TestCase("A New World *live debut* >")]
    [TestCase("3 is the Magic #")]
    [TestCase("C++")]
    [TestCase("Jam > C#")]
    public void DoNotHidePunctuationAsUnresolvedMarkers(string title)
    {
        new TrackFootnotes(title, null, []).Read([(1, title)]).Single().Should().BeEmpty();
    }
}
