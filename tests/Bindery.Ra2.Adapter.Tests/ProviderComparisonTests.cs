// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Bindery.Ra2.Adapter;
using Xunit;

namespace Bindery.Ra2.Adapter.Tests;

/// <summary>
/// ERM-501: one session/client contract against both relay providers: the
/// adapter's control-plane, native-relay and tunnel-port clients against a real
/// control plane, Bindery's native relay and the pinned CnCNet tunnel
/// container. The adapter has no CnCNet datagram client, so this test frames
/// those datagrams itself. The "players" are this test:
/// no game, no spawner, so nothing here says either provider carries an RA2
/// match. Run with deploy/provider-comparison/run.sh; skipped otherwise.
/// </summary>
public sealed class ProviderComparisonTests
{
    private const string Hash = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private sealed class ComparisonFactAttribute : FactAttribute
    {
        public ComparisonFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("BINDERY_COMPARISON_NATIVE_URL") is null)
                Skip = "run deploy/provider-comparison/run.sh";
        }
    }

    private static Uri Url(string name) => new(Environment.GetEnvironmentVariable(name)
        ?? throw new InvalidOperationException($"{name} is not set"));

    [ComparisonFact]
    public async Task SameSessionContractRunsOnTheNativeRelay()
    {
        using Contract contract = await Contract.CreateAsync(Url("BINDERY_COMPARISON_NATIVE_URL"));
        TwoClientMatchDriver driver = new(contract.Client, contract.Service);
        await using TwoClientMatch match = await driver.PrepareAsync(
            contract.Request, contract.First, contract.Second, contract.Key("session"), contract.Key("a"), contract.Key("b"));

        await contract.RunToRunningAsync(match.First.Configuration, match.Second.Configuration);
        // The relay learns an address from a client's first authenticated packet.
        await match.First.Relay.SendAsync(match.Second.Enrollment.ClientId, "hello"u8.ToArray());
        await match.Second.Relay.SendAsync(match.First.Enrollment.ClientId, "b-to-a"u8.ToArray());
        Assert.Equal("b-to-a", await ReceiveTextAsync(match.First.Relay));
        await match.First.Relay.SendAsync(match.Second.Enrollment.ClientId, "a-to-b"u8.ToArray());
        string received = await ReceiveTextAsync(match.Second.Relay);
        if (received == "hello") received = await ReceiveTextAsync(match.Second.Relay);
        Assert.Equal("a-to-b", received);
        await contract.EndAsync(match.First.Configuration, match.Second.Configuration, match.Session.SessionId);

        // Incompatibility with the lifecycle: ending the session does not
        // close the native allocation. It forwards until its own lease ends.
        await match.Second.Relay.SendAsync(match.First.Enrollment.ClientId, "after-end"u8.ToArray());
        Assert.Equal("after-end", await ReceiveTextAsync(match.First.Relay));

        // Someone who knows an enrolled client id but not its transport key.
        await using BinderyRelayClient stranger = await BinderyRelayClient.ConnectAsync(
            match.First.Relay.Placement, match.Second.Enrollment.ClientId,
            Convert.ToBase64String(new byte[32]).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
        // Several sends, so the sequence passes the genuine client's and the
        // replay window cannot be what drops them.
        for (int i = 0; i < 8; i++)
            await stranger.SendAsync(match.First.Enrollment.ClientId, "forged"u8.ToArray());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReceiveTextAsync(match.First.Relay, TimeSpan.FromSeconds(1)));
    }

    [ComparisonFact]
    public async Task SameSessionContractRunsOnThePrivateCncNetTunnel()
    {
        using Contract contract = await Contract.CreateAsync(Url("BINDERY_COMPARISON_CNCNET_URL"));
        CncNetPrivateMatchDriver driver = new(contract.Client, contract.Service);
        await using PreparedLiveMatch match = await driver.PrepareLiveAsync(
            contract.Request, contract.First, contract.Second, contract.Key("session"), contract.Key("a"), contract.Key("b"));

        // Incompatibility: the client is told no transport credential applies,
        // although enrollment issued one.
        Assert.Null(match.First.Configuration.RelayCredential);
        Assert.False(string.IsNullOrEmpty(match.First.Enrollment.TransportCredential));

        await contract.RunToRunningAsync(match.First.Configuration, match.Second.Configuration);
        // Incompatibility: the peer address is not in the session contract.
        // Ports come from the tunnel itself, unrecorded by the control plane.
        using HttpClient tunnel = new();
        IReadOnlyList<int> ids = await TunnelPortAllocation.RequestAsync(tunnel, Url("BINDERY_COMPARISON_TUNNEL_V2"), 2);
        IPEndPoint endpoint = new(IPAddress.Parse(match.First.Configuration.RelayHost!), match.First.Configuration.RelayPort!.Value);
        // The tunnel binds an id to the address that first used it, so the same
        // sockets are kept to ask what happens after the session ends.
        using UdpClient first = new(AddressFamily.InterNetwork);
        using UdpClient second = new(AddressFamily.InterNetwork);
        await ExchangeThroughTunnelAsync(endpoint, ids[0], ids[1], first, second);
        await contract.EndAsync(match.First.Configuration, match.Second.Configuration, match.Session.SessionId);

        // Incompatibility: the tunnel has no notion of the session. A party
        // that never enrolled gets its own ids and is carried, and ids from an
        // ended session are not revoked.
        await ExchangeThroughTunnelAsync(endpoint, ids[0], ids[1], first, second);
        IReadOnlyList<int> strangers = await TunnelPortAllocation.RequestAsync(tunnel, Url("BINDERY_COMPARISON_TUNNEL_V2"), 2);
        using UdpClient third = new(AddressFamily.InterNetwork);
        using UdpClient fourth = new(AddressFamily.InterNetwork);
        await ExchangeThroughTunnelAsync(endpoint, strangers[0], strangers[1], third, fourth);
    }

    /// <summary>
    /// CnCNet tunnel V2 framing: two big-endian 16-bit ids, then payload. The
    /// tunnel forwards the datagram unchanged to the receiver id's address.
    /// </summary>
    private static async Task ExchangeThroughTunnelAsync(IPEndPoint tunnel, int firstId, int secondId, UdpClient first, UdpClient second)
    {
        byte[] Frame(int from, int to, string text)
        {
            byte[] datagram = new byte[4 + text.Length];
            BinaryPrimitives.WriteUInt16BigEndian(datagram, (ushort)from);
            BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(2), (ushort)to);
            Encoding.ASCII.GetBytes(text, datagram.AsSpan(4));
            return datagram;
        }

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(3));
        // Each sender's first datagram registers its address with the tunnel.
        await first.SendAsync(Frame(firstId, secondId, "hello"), tunnel, timeout.Token);
        await Task.Delay(100, timeout.Token);
        byte[] reply = Frame(secondId, firstId, "b-to-a");
        await second.SendAsync(reply, tunnel, timeout.Token);
        Assert.Equal(reply, (await first.ReceiveAsync(timeout.Token)).Buffer);
        byte[] forward = Frame(firstId, secondId, "a-to-b");
        await first.SendAsync(forward, tunnel, timeout.Token);
        // On a reused socket pair the second's queue may still hold a "hello".
        byte[] got = (await second.ReceiveAsync(timeout.Token)).Buffer;
        if (!got.AsSpan().SequenceEqual(forward)) got = (await second.ReceiveAsync(timeout.Token)).Buffer;
        Assert.Equal(forward, got);
    }

    private static async Task<string> ReceiveTextAsync(BinderyRelayClient relay, TimeSpan? wait = null)
    {
        using CancellationTokenSource timeout = new(wait ?? TimeSpan.FromSeconds(3));
        return Encoding.ASCII.GetString((await relay.ReceiveAsync(timeout.Token)).Payload);
    }

    /// <summary>The provider-independent half: identities, session, lifecycle.</summary>
    private sealed class Contract : IDisposable
    {
        private readonly HttpClient http;
        private readonly string run = Guid.NewGuid().ToString("N")[..10];

        private Contract(Uri service)
        {
            Service = service;
            http = new HttpClient { BaseAddress = service };
            Client = new BinderyAdapterClient(http);
        }

        public Uri Service { get; }
        public BinderyAdapterClient Client { get; }
        public MatchClientDefinition First { get; private set; } = null!;
        public MatchClientDefinition Second { get; private set; } = null!;

        public SessionCreationRequest Request { get; } = new(
            new SessionCompatibility("synthetic", "1", Hash, "bindery.ra2-adapter", "0.1.0", "none", Hash, "none", Hash),
            new ParticipantPolicy(2, 2, 0),
            new PlacementIntent(["eu-north"], 150),
            new CapturePolicy(false, false, false));

        public string Key(string name) => $"comparison-{run}-{name}";

        public static async Task<Contract> CreateAsync(Uri service)
        {
            Contract contract = new(service);
            contract.First = await contract.PlayerAsync("a");
            contract.Second = await contract.PlayerAsync("b");
            return contract;
        }

        private async Task<MatchClientDefinition> PlayerAsync(string name)
        {
            IdentityCredentials identity = await Client.CreateIdentityAsync($"cmp-{run}-{name}", null, Key("identity-" + name), CancellationToken.None);
            return new(identity, "instance-" + name, ClientClass.Player, new AdapterIdentity("bindery.ra2-adapter", "0.1.0"),
                new CompatibilityHashes(Hash, Hash, Hash), [new RegionProbe("eu-north", 1)]);
        }

        public async Task RunToRunningAsync(params AdapterConfiguration[] clients)
        {
            await ReportAsync(LifecycleKind.Ready, clients);
            await ReportAsync(LifecycleKind.Started, clients);
            foreach (AdapterConfiguration client in clients)
                Assert.True(await Client.HeartbeatAsync(client) > DateTimeOffset.UtcNow);
            Assert.Equal(SessionPhase.Running, (await Client.GetSessionAsync(clients[0].SessionId)).Phase);
        }

        public async Task EndAsync(AdapterConfiguration first, AdapterConfiguration second, string sessionId)
        {
            await ReportAsync(LifecycleKind.Exited, first, second);
            Assert.Equal(SessionPhase.Ended, (await Client.GetSessionAsync(sessionId)).Phase);
        }

        private async Task ReportAsync(LifecycleKind kind, params AdapterConfiguration[] clients)
        {
            foreach (AdapterConfiguration client in clients)
                await Client.ReportAsync(client, new LifecycleReport(Key($"{kind}-{client.ClientId}"), kind, "comparison"), CancellationToken.None);
        }

        public void Dispose() => http.Dispose();
    }
}
