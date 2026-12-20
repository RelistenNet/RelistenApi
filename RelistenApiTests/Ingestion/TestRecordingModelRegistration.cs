using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Relisten.Import;
using Relisten.Ingestion;
using Relisten.Normalization.Songs;

namespace RelistenApiTests.Ingestion;

[TestFixture]
public class TestRecordingModelRegistration
{
    [TestCase(null, "gpt-6-luna")]
    [TestCase("custom-model", "custom-model")]
    public void LiveRecordingProviderUsesTheRequestedModelWithoutChangingOtherConsumers(
        string? configured,
        string expected
    )
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["OpenAI:Model"] = configured;
        using var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(config)
            .AddRelistenCatalogServices()
            .BuildServiceProvider();
        using var scope = services.CreateScope();
        var live = scope.ServiceProvider.GetRequiredKeyedService<ICatalogueModel>(
            nameof(RecordingIngestor)
        );
        live.ModelId.Should().Be(expected);
        config["OpenAI:Model"].Should().Be(configured);
    }
}
