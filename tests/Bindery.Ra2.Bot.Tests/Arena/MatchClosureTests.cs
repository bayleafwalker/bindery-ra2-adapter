// SPDX-License-Identifier: GPL-3.0-or-later
using Bindery.Ra2.Bot.Arena;
using Bindery.Ra2.Bot.Runtime;
using Bindery.Ra2.Bot.Tests.Runtime;
using Xunit;

namespace Bindery.Ra2.Bot.Tests.Arena;

public sealed class MatchClosureTests
{
    [Fact]
    public void Finish_records_every_uncollected_request_without_polling_or_changing_cancellation()
    {
        NeverStrategist primary = new(), fallback = new(), shadow = new();
        DecisionLog log = new();
        BotRuntime runtime = Runtimes.Create(primary, fallback, shadow, log: log);
        using BotArenaAgent agent = new(runtime, log, []);
        agent.Tick(Frames.At(0));
        long proposals = runtime.Metrics.Proposals;
        long failures = runtime.Metrics.ProposalsFailed;

        agent.Finish(false, 0, 100);

        DecisionRecord[] requests = [.. log.Records.Where(r => r.Kind == RuntimeRecordKinds.Request)];
        DecisionRecord[] closed = [.. log.Records.Where(r => r.Kind == "strategy.request_closed")];
        Assert.Equal(3, requests.Length);
        Assert.Equal(3, closed.Length);
        Assert.Equal(DecisionRecordKinds.MatchResult, log.Records[^1].Kind);
        foreach (DecisionRecord request in requests)
        {
            DecisionRecord closure = Assert.Single(closed, r => r.Data.GetProperty("role").GetString() == request.Data.GetProperty("role").GetString());
            Assert.Equal(request.Data.GetProperty("strategistId").GetString(), closure.Data.GetProperty("strategistId").GetString());
            Assert.Equal(request.Time.Frame, closure.Data.GetProperty("requestFrame").GetInt64());
            Assert.Equal(request.SnapshotVersion, closure.Data.GetProperty("requestVersion").GetInt64());
            Assert.Equal("match_ended", closure.Data.GetProperty("reason").GetString());
        }
        Assert.Equal(proposals, runtime.Metrics.Proposals);
        Assert.Equal(failures, runtime.Metrics.ProposalsFailed);
        Assert.All(primary.Tokens.Concat(fallback.Tokens).Concat(shadow.Tokens), token => Assert.False(token.IsCancellationRequested));
        Assert.Equal(log.ComputeHash(), agent.Stats.DecisionLogHash);

        agent.Dispose();
        Assert.All(primary.Tokens.Concat(fallback.Tokens).Concat(shadow.Tokens), token => Assert.True(token.IsCancellationRequested));
    }
}
