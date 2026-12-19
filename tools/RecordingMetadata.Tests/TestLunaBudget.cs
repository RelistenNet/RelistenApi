using System;
using System.IO;
using FluentAssertions;
using NUnit.Framework;
using Relisten.Normalization.Songs;

namespace Relisten.RecordingMetadata.Tests;

[TestFixture]
public class TestLunaBudget
{
    private DirectoryInfo folder = null!;

    [SetUp]
    public void SetUp()
    {
        folder = Directory.CreateTempSubdirectory();
    }

    [TearDown]
    public void CleanUp()
    {
        folder.Delete(recursive: true);
    }

    [Test]
    public void PausingStopsNewReservationsAndPreservesTheCostOfAnInFlightRequest()
    {
        using var budget = new LunaBudget(folder.FullName, 1m);
        using var stop = new CancellationTokenSource();
        var first = budget.Reserve("in flight", stop.Token);
        stop.Cancel();

        Action late = () => budget.Reserve("waiting", stop.Token);
        late.Should().Throw<OperationCanceledException>();
        budget.Settle(first, new ModelReply("{}", 2000, 1000));
        budget.Committed.Should().Be(0.00075m);
    }

    [Test]
    public void ACacheWithReceiptsCannotStartAnotherLiveRunWithoutTheCap()
    {
        using var cache = new DiskCache(folder.FullName);
        using var budget = new LunaBudget(folder.FullName, 1m);
        budget.Reserve("in flight");

        Action live = () => SnapshotModel.Create(cache, offline: false);
        live.Should().Throw<ArgumentException>().WithMessage("*--budget-usd*");
        Action replay = () => SnapshotModel.Create(cache, offline: true);
        replay.Should().NotThrow();
    }

    [Test]
    public void ASecondWriterCannotSpendAgainstTheSameBalance()
    {
        using var owner = new LunaBudget(folder.FullName, 0.04m);
        owner.Reserve("first");

        Action startAnother = () => new LunaBudget(folder.FullName, 0.04m).Dispose();
        startAnother.Should().Throw<IOException>();
    }

    [Test]
    public void ARestartCountsCompletedAndUnansweredCallsButReleasesRejectedOnes()
    {
        using (var budget = new LunaBudget(folder.FullName, 0.09m))
        {
            budget.Settle(budget.Reserve("completed"), new ModelReply("{}", 2000, 1000));
            budget.Reject(budget.Reserve("rate limited"));
            budget.Reserve("lost connection");
            budget.Settle(budget.Reserve("no usage"), new ModelReply("{}", 0, 0));
        }

        using var resumed = new LunaBudget(folder.FullName, 0.09m);
        resumed.Committed.Should().Be(0.08075m);
        Action send = () => resumed.Reserve("next");
        send.Should().Throw<BudgetReachedException>();
    }

    [TestCase("""{"attempt":1,"inputTokens":0,"outputTokens":0,"response":"chatcmpl-x"}""")]
    [TestCase("""{"attempt":1,"inputTokens":1000,"outputTokens":""")]
    public void AnUnusableReceiptCannotFreeBudgetOnRestart(string incomplete)
    {
        using (var budget = new LunaBudget(folder.FullName, 0.04m))
        {
            budget.Reserve("awaiting answer");
        }

        File.AppendAllText(Path.Combine(folder.FullName, "luna-usage.jsonl"), incomplete + "\n");

        Action resume = () => new LunaBudget(folder.FullName, 0.04m).Dispose();
        resume.Should().Throw<InvalidDataException>();
    }
}
