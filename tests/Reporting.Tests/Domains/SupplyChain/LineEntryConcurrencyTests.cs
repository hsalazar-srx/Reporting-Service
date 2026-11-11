using System.Collections.Concurrent;
using Dapper;
using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// Real writers racing on a real SQLite file (LL-001, check 5): two people saving at once, the same field from the
/// same stale screen, many writers on many lines, and a buyer saving while the daily sync rewrites their line.
///
/// The guarantee under test: every save either commits completely or reports why not; no change is lost; and the
/// entry a line shows is always the last change its history records. The writes are short, so within the 5 s wait
/// limit no save should ever be "busy".
/// </summary>
public sealed class LineEntryConcurrencyTests : LineEntryTestBase
{
    /// <summary>Starts every piece of work at the same moment and returns their results. Fails the test on a hang.</summary>
    private static T[] RunTogether<T>(params Func<T>[] work)
    {
        using var start = new Barrier(work.Length);
        var tasks = work.Select(w => Task.Run(() => { start.SignalAndWait(); return w(); })).ToArray();
        Task.WaitAll(tasks, TimeSpan.FromSeconds(60)).Should().BeTrue("writers must not deadlock");
        return tasks.Select(t => t.Result).ToArray();
    }

    /// <summary>
    /// Every (line, field) where the entry shows something other than the latest change in the history. Empty means
    /// the entry and its history agree, so no write was lost or half-applied.
    /// </summary>
    private List<string> Disagreements()
    {
        using var connection = Connect();
        var found = new List<string>();
        foreach (var field in new[] { "Category", "Details", "PlannersNotes" })
        {
            found.AddRange(connection.Query<string>($"""
                SELECT e.LineKey || ' ' || '{field}: entry=' || COALESCE(e.{field}, 'null') || ' history=' || COALESCE(
                           (SELECT c.NewValue FROM EntryChange c
                             WHERE c.Division = e.Division AND c.LineKey = e.LineKey AND c.Field = '{field}'
                             ORDER BY c.Id DESC LIMIT 1), 'null')
                  FROM LineEntry e
                 WHERE e.{field} IS NOT (SELECT c.NewValue FROM EntryChange c
                                          WHERE c.Division = e.Division AND c.LineKey = e.LineKey AND c.Field = '{field}'
                                          ORDER BY c.Id DESC LIMIT 1);
                """));
        }
        return found;
    }

    private (string? Details, string? Notes) Entry(string lineKey)
    {
        using var connection = Connect();
        return connection.QuerySingle<(string? Details, string? Notes)>(
            "SELECT Details, PlannersNotes FROM LineEntry WHERE LineKey = @lineKey;", new { lineKey });
    }

    // ---- two people, different fields ---------------------------------------------------------------

    [Fact]
    public void TwoPeopleSavingDifferentFieldsAtOnce_BothChangesSurvive_EveryRound()
    {
        const int rounds = 30;
        for (var round = 1; round <= rounds; round++)
        {
            var results = RunTogether(
                () => Service().Update(Manager(), Division, OwnLine, new EntryUpdate(Details: $"details {round}")),
                () => Service().Update(Planner(), Division, OwnLine, new EntryUpdate(PlannersNotes: $"notes {round}")));

            results.Should().OnlyContain(r => r.Status == EntryUpdateStatus.Saved, $"round {round}");
        }

        Entry(OwnLine).Should().Be(($"details {rounds}", $"notes {rounds}"));
        ChangeCount().Should().Be(rounds * 2);
        Disagreements().Should().BeEmpty();
    }

    // ---- two people, the same field, the same stale screen ------------------------------------------

    [Fact]
    public void TwoPeopleSavingTheSameFieldFromTheSameScreen_ExactlyOneWins_AndTheOtherIsToldWho()
    {
        const int rounds = 25;
        string? seen = null;   // what both screens are showing at the start of the round

        for (var round = 1; round <= rounds; round++)
        {
            var expected = new Dictionary<EntryField, string?> { [EntryField.Details] = seen };
            var results = RunTogether(
                () => Service().Update(Manager(@"SRXGLOBAL\amanager"), Division, OwnLine,
                    new EntryUpdate(Details: $"a{round}", Expected: expected)),
                () => Service().Update(Manager(@"SRXGLOBAL\bmanager"), Division, OwnLine,
                    new EntryUpdate(Details: $"b{round}", Expected: expected)));

            var winner = results.Should().ContainSingle(r => r.Status == EntryUpdateStatus.Saved, $"round {round}").Subject;
            var loser = results.Should().ContainSingle(r => r.Status == EntryUpdateStatus.Conflict, $"round {round}").Subject;
            loser.ChangedBy.Should().Be(winner.Entry!.UpdatedBy, "the loser is told who got there first");
            seen = winner.Entry.Details;
        }

        ChangeCount().Should().Be(rounds, "only the winners' changes were written");
        Entry(OwnLine).Details.Should().Be(seen);
        Disagreements().Should().BeEmpty();
    }

    // ---- many writers, many lines --------------------------------------------------------------------

    [Fact]
    public void ManyWritersOnManyLinesAndOneHotLine_LoseNothing()
    {
        const int writers = 8, perWriter = 25, lines = 24;
        var day = new DateOnly(2026, 11, 9);
        Store.ApplySnapshot("L", "MSP-many.xlsx", day.ToDateTime(new TimeOnly(5, 50)), day,
            Enumerable.Range(0, lines).Select(i => WorkbenchStoreTests.Component(Mo, $"S{i}") with { Buyer = OwnBuyer })
                .Append(WorkbenchStoreTests.Component(Mo, "HOT") with { Buyer = OwnBuyer })
                .Prepend(WorkbenchStoreTests.Header(Mo)).ToList(),
            Now, Now.AddMinutes(1));

        var hot = $"{Mo}|HOT|1";
        var statuses = new ConcurrentBag<EntryUpdateStatus>();
        var work = Enumerable.Range(0, writers).Select<int, Func<int>>(w => () =>
        {
            for (var n = 0; n < perWriter; n++)
            {
                var line = $"{Mo}|S{(w + n * writers) % lines}|1";
                statuses.Add(Service().Update(Manager($@"SRXGLOBAL\writer{w}"), "L", line, new EntryUpdate(Details: $"w{w}-{n}")).Status);
                statuses.Add(Service().Update(Manager($@"SRXGLOBAL\writer{w}"), "L", hot, new EntryUpdate(Details: $"hot w{w}-{n}")).Status);
            }
            return w;
        }).ToArray();

        RunTogether(work);

        statuses.Should().HaveCount(writers * perWriter * 2).And.OnlyContain(s => s == EntryUpdateStatus.Saved);
        ChangeCount().Should().Be(writers * perWriter * 2, "every save left exactly one history row");
        Disagreements().Should().BeEmpty();
    }

    // ---- a save racing the daily sync ----------------------------------------------------------------

    [Fact]
    public void ABuyerSavingWhileTheSyncMovesTheirLineBetweenBuyers_NeverBreaks_AndNeverLeavesHalfAnEntry()
    {
        const int iterations = 25;
        var day = new DateOnly(2026, 11, 9);
        var statuses = new List<EntryUpdateStatus>();

        RunTogether<int>(
            () =>
            {
                // The sync alternates ITEM1 between its owner and another buyer, as MSP does when a line is reassigned.
                for (var i = 0; i < iterations; i++)
                    Store.ApplySnapshot(Division, $"MSP-race-{i}.xlsx", Now.AddMinutes(i + 1), day,
                    [
                        WorkbenchStoreTests.Header(Mo),
                        WorkbenchStoreTests.Component(Mo, "ITEM1") with { Buyer = i % 2 == 0 ? OtherBuyer : OwnBuyer },
                        WorkbenchStoreTests.Component(Mo, "ITEM2") with { Buyer = OtherBuyer },
                        WorkbenchStoreTests.Component(Mo, "ITEM3") with { Buyer = GenericBuyer },
                    ], Now, Now.AddMinutes(i + 2));
                return 0;
            },
            () =>
            {
                for (var n = 0; n < iterations * 2; n++)
                    statuses.Add(Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(Details: $"n{n}")).Status);
                return 0;
            });

        // Each save either happened while the line was theirs, or was told the line is not theirs; never busy, never an error.
        statuses.Should().OnlyContain(s => s == EntryUpdateStatus.Saved || s == EntryUpdateStatus.NotFound);
        ChangeCount().Should().Be(statuses.Count(s => s == EntryUpdateStatus.Saved));
        Disagreements().Should().BeEmpty();
    }
}
