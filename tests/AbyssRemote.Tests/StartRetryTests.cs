using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AbyssRemote.Host;
using AbyssRemote.Host.App;

namespace AbyssRemote.Tests;

/// <summary>A start that failed is tried again without anyone asking: soon at first, then once a
/// minute. These tests feed the rule the server's statuses and a clock of their own.</summary>
[TestClass]
public sealed class StartRetryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);
    private static readonly HostRunOptions Options = new(Lan: false, Port: 8444);

    private static HostStatus Failed(StartProblemKind kind = StartProblemKind.PortInUse) =>
        new(HostPhase.Failed, Options, Problem: new StartProblem(kind, "Port 8444 is already used by another program."));

    private static HostStatus Starting() => new(HostPhase.Starting, Options);

    private static HostStatus Running() =>
        new(HostPhase.Running, Options, new RunningHost(8444, false, "https://127.0.0.1:8444", [], "AA", "BB", [], "root.cer"));

    [TestMethod]
    public void ATryFollowsAFailedStartSoonAndLaterOnesComeOnceAMinute()
    {
        var retry = new StartRetry();
        var now = T0;
        var waits = new List<TimeSpan>();
        for (int attempt = 0; attempt < 6; attempt++)
        {
            retry.Seen(Failed(), now);
            var wait = attempt < StartRetry.FirstWaits.Length ? StartRetry.FirstWaits[attempt] : StartRetry.LaterWait;
            Assert.IsFalse(retry.Due(now + wait - TimeSpan.FromSeconds(1)), $"too early for try {attempt + 1}");
            Assert.IsTrue(retry.Due(now + wait), $"try {attempt + 1} is due");
            Assert.IsFalse(retry.Due(now + wait + TimeSpan.FromSeconds(1)), "asked for once, not every second");
            waits.Add(wait);
            now += wait;
            retry.Seen(Starting(), now); // the try is under way
        }
        CollectionAssert.AreEqual(new[] { 5, 15, 30, 60, 60, 60 }, waits.Select(w => (int)w.TotalSeconds).ToArray());
        Assert.AreEqual(6, retry.Failed);
    }

    [TestMethod]
    public void OnceTheServerRunsTheCountStartsOver()
    {
        var retry = new StartRetry();
        retry.Seen(Failed(), T0);
        retry.Seen(Starting(), T0.AddSeconds(5));
        retry.Seen(Failed(), T0.AddSeconds(6));
        retry.Seen(Starting(), T0.AddSeconds(21));
        retry.Seen(Running(), T0.AddSeconds(22));
        Assert.AreEqual(0, retry.Failed);
        Assert.IsFalse(retry.Due(T0.AddHours(1)), "nothing is tried while it runs");

        // Much later it fails again: that is a new outage, with a short first wait.
        retry.Seen(Failed(), T0.AddDays(1));
        Assert.IsTrue(retry.Due(T0.AddDays(1) + StartRetry.FirstWaits[0]));
    }

    [TestMethod]
    public void AMissingPartOfTheProgramIsNotTriedAgain()
    {
        var retry = new StartRetry();
        retry.Seen(Failed(StartProblemKind.WebUiMissing), T0);
        Assert.IsFalse(retry.Due(T0.AddHours(1)));
        Assert.IsFalse(StartRetry.CanPass(StartProblemKind.WebUiMissing));
        foreach (var kind in new[] { StartProblemKind.PortInUse, StartProblemKind.PortNotAllowed, StartProblemKind.StateFile, StartProblemKind.Certificates, StartProblemKind.Other })
            Assert.IsTrue(StartRetry.CanPass(kind), kind.ToString());
    }

    [TestMethod]
    public void TheSameFailureReportedTwiceCountsOnce()
    {
        var retry = new StartRetry();
        var failure = Failed();
        retry.Seen(failure, T0);
        retry.Seen(failure, T0.AddSeconds(3));
        Assert.AreEqual(1, retry.Failed);
        Assert.IsTrue(retry.Due(T0 + StartRetry.FirstWaits[0]), "the wait counts from the failure, not from the repeat");
    }

    [TestMethod]
    public void WhileATryIsUnderWayNoOtherIsStarted()
    {
        var retry = new StartRetry();
        retry.Seen(Failed(), T0);
        retry.Seen(Starting(), T0.AddSeconds(2)); // the user clicked "Try again" before the wait was over
        Assert.IsFalse(retry.Due(T0.AddMinutes(5)));
    }
}

/// <summary>A pairing lasts until the device is revoked. A browser forgets a cookie when its
/// time is up, so the cookie is set for as long as browsers allow and set again on every visit.</summary>
[TestClass]
public sealed class PairingLifetimeTests
{
    [TestMethod]
    public async Task APairedBrowserGetsItsCookieForAsLongAsBrowsersKeepOne()
    {
        await using var server = await TestServer.StartAsync();
        using var client = await server.PairAsync();
        var left = client.SessionCookie!.Expires.ToUniversalTime() - DateTime.UtcNow;
        Assert.IsTrue(left > StateStore.CookieLifetime - TimeSpan.FromMinutes(5) && left <= StateStore.CookieLifetime, $"kept for {left.TotalDays:0} days");
    }

    [TestMethod]
    public async Task EveryVisitSetsTheSameCookieAgainSoADeviceInUseNeverDropsOut()
    {
        await using var server = await TestServer.StartAsync(AwayClient.Host);
        using var client = await server.PairAsync();
        string value = client.SessionCookie!.Value;
        using (var me = await client.Http.GetAsync("/api/v1/me"))
        {
            Assert.AreEqual(HttpStatusCode.OK, me.StatusCode);
            string set = string.Join("\n", me.Headers.GetValues("Set-Cookie")).ToLowerInvariant();
            StringAssert.Contains(set, $"{AbyssServer.SessionCookie}={value}".ToLowerInvariant(), "the same key, not a new one");
            foreach (string rule in new[] { "httponly", "secure", "samesite=strict", "expires=" }) StringAssert.Contains(set, rule);
        }

        // The same at the away address, with the away key.
        using var away = new AwayClient(server);
        using (var paired = await away.PostJsonAsync("/api/v1/pair", new { code = server.Pairing.Rotate(), label = "Phone" }))
            Assert.AreEqual(HttpStatusCode.OK, paired.StatusCode);
        string awayValue = away.SessionCookie!.Value;
        using (var me = await away.Http.GetAsync("/api/v1/me"))
            StringAssert.Contains(string.Join("\n", me.Headers.GetValues("Set-Cookie")), $"{AbyssServer.SessionCookie}={awayValue}");

        // Someone who is not paired gets nothing to keep.
        using var stranger = server.CreateClient();
        using var refused = await stranger.Http.GetAsync("/api/v1/me");
        Assert.AreEqual(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.IsFalse(refused.Headers.Contains("Set-Cookie"));
    }

    [TestMethod]
    public async Task TheDeviceListNamesNoExpiryDate()
    {
        await using var server = await TestServer.StartAsync();
        using var client = await server.PairAsync("Phone");
        var devices = await client.Http.GetFromJsonAsync<JsonElement>("/api/v1/devices");
        var device = devices.EnumerateArray().Single();
        Assert.AreEqual("Phone", device.GetProperty("name").GetString());
        Assert.IsFalse(device.TryGetProperty("expiresUtc", out _));
    }
}
