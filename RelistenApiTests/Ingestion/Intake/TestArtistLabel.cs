using Relisten.Normalization.Artists;

namespace RelistenApiTests.Ingestion.Intake;

[TestFixture]
public class TestArtistLabel
{
    [TestCase("The Grateful Dead", "grateful dead")]
    [TestCase("grateful dead.", "grateful dead")]
    [TestCase("Grateful  Dead", "grateful dead")]
    [TestCase("Tyler Childers & The Food Stamps", "tyler childers and the food stamps")]
    [TestCase("Björk", "bjork")]
    public void NormalizeGroupsCaseAndPunctuationAndLeadingThe(string creator, string label) =>
        Assert.That(ArtistLabel.Normalize([creator]), Is.EqualTo(label));

    [Test]
    public void MultipleCreatorsFormOneLabel()
    {
        string[] creators = ["Jerry Garcia", "David Grisman"];
        string[] reversed = ["David Grisman", "Jerry Garcia"];

        Assert.That(ArtistLabel.Normalize(creators), Is.EqualTo("jerry garcia; david grisman"));
        Assert.That(ArtistLabel.Normalize(reversed), Is.EqualTo(ArtistLabel.Normalize(creators)));
        Assert.That(ArtistLabel.RawCreator(reversed), Is.EqualTo("David Grisman; Jerry Garcia"));
    }

    [Test]
    public void MissingCreatorHasItsOwnLabel()
    {
        Assert.That(ArtistLabel.Normalize([]), Is.EqualTo("(no performer)"));
        Assert.That(ArtistLabel.Display([]), Is.EqualTo("(no performer)"));
        Assert.That(ArtistLabel.RawCreator([]), Is.Empty);
    }
}
