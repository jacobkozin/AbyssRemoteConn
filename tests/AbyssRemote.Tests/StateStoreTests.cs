using AbyssRemote.Host;

namespace AbyssRemote.Tests;

[TestClass]
public sealed class StateStoreTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 20, 12, 0, 0, TimeSpan.Zero);
    private string _dir = "";

    [TestInitialize]
    public void CreateFolder() => _dir = Directory.CreateTempSubdirectory("abyss-state-test-").FullName;

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_dir, recursive: true);

    [TestMethod]
    public void PairedCookieAuthenticatesAndOnlyAHashIsStored()
    {
        var store = new StateStore(_dir, new ManualClock(Start));
        var (id, secret) = store.Pair("Jacob's iPhone");

        Assert.AreEqual(id, store.Authenticate($"{id}.{secret}")?.Id);
        string saved = File.ReadAllText(Path.Combine(_dir, "settings.json"));
        Assert.IsFalse(saved.Contains(secret, StringComparison.OrdinalIgnoreCase), "the session secret must never be written to disk");
    }

    [TestMethod]
    public void WrongOrMalformedCookiesAreRejected()
    {
        var store = new StateStore(_dir, new ManualClock(Start));
        var (id, secret) = store.Pair("phone");
        string otherSecret = new('A', 64);

        Assert.IsNull(store.Authenticate($"{id}.{otherSecret}"));
        Assert.IsNull(store.Authenticate(secret));
        Assert.IsNull(store.Authenticate($"{id}.{secret}.extra"));
        Assert.IsNull(store.Authenticate(""));
        Assert.IsNull(store.Authenticate(null));
    }

    [TestMethod]
    public void APairingLastsUntilTheDeviceIsRevoked()
    {
        var clock = new ManualClock(Start);
        var store = new StateStore(_dir, clock);
        var (id, secret) = store.Pair("phone");

        clock.Advance(TimeSpan.FromDays(3 * 365));
        Assert.IsTrue(store.IsActive(id));
        Assert.AreEqual(id, store.Authenticate($"{id}.{secret}")?.Id, "three years later");
        Assert.AreEqual(1, new StateStore(_dir, clock).Devices().Count, "and after a restart");

        Assert.IsTrue(store.Revoke(id));
        Assert.IsNull(store.Authenticate($"{id}.{secret}"));
        Assert.IsFalse(store.IsActive(id));
    }

    /// <summary>Like an antivirus looking at the file right after Windows started: it has the
    /// file open for reading, so the file cannot be replaced until it lets go.</summary>
    [TestMethod]
    public void AFileThatAnotherProgramHoldsForAMomentIsStillSaved()
    {
        var store = new StateStore(_dir, new ManualClock(Start));
        store.Pair("first");
        string file = Path.Combine(_dir, "settings.json");
        var busy = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = Task.Run(async () =>
        {
            await Task.Delay(350);
            busy.Dispose();
        });

        store.Pair("second"); // waits a little, then saves

        release.Wait();
        Assert.AreEqual(2, new StateStore(_dir).Devices().Count, "both are in the file");
        Assert.IsFalse(File.Exists(file + ".tmp"), "nothing is left lying around");
    }

    [TestMethod]
    public void AFileThatIsHeldForAMomentIsStillRead()
    {
        new StateStore(_dir, new ManualClock(Start)).Pair("phone");
        string file = Path.Combine(_dir, "settings.json");
        var busy = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var release = Task.Run(async () =>
        {
            await Task.Delay(350);
            busy.Dispose();
        });

        var store = new StateStore(_dir); // waits a little, then reads

        release.Wait();
        Assert.AreEqual(1, store.Devices().Count);
    }

    [TestMethod]
    public void AFileThatStaysOutOfReachIsCalledOutOfReachNotDamaged()
    {
        new StateStore(_dir, new ManualClock(Start)).Pair("phone");
        string file = Path.Combine(_dir, "settings.json");
        string before = File.ReadAllText(file);
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var error = Assert.Throws<InvalidOperationException>(() => new StateStore(_dir));
            StringAssert.StartsWith(error.Message, "Cannot open");
            StringAssert.Contains(error.Message, "NOT changed");
            Assert.IsFalse(error.Message.Contains("Move that file"), "it is not damaged, so nobody is told to move it");
        }
        Assert.AreEqual(before, File.ReadAllText(file));
        Assert.AreEqual(1, new StateStore(_dir).Devices().Count, "and it reads again once it is free");
    }

    [TestMethod]
    public void ADamagedFileIsCalledDamagedAndLeftAsItIs()
    {
        string file = Path.Combine(_dir, "settings.json");
        File.WriteAllText(file, "{ this is not what Abyss Remote wrote");
        var error = Assert.Throws<InvalidOperationException>(() => new StateStore(_dir));
        StringAssert.StartsWith(error.Message, "Cannot read");
        StringAssert.Contains(error.Message, "Move that file somewhere safe");
        Assert.AreEqual("{ this is not what Abyss Remote wrote", File.ReadAllText(file));
    }

    [TestMethod]
    public void RevokedDevicesStopWorkingAndSurviveRestart()
    {
        var store = new StateStore(_dir, new ManualClock(Start));
        var (keep, keepSecret) = store.Pair("keep");
        var (drop, dropSecret) = store.Pair("drop");

        Assert.IsTrue(store.Revoke(drop));
        Assert.IsFalse(store.Revoke(drop));

        var reloaded = new StateStore(_dir, new ManualClock(Start));
        Assert.IsNull(reloaded.Authenticate($"{drop}.{dropSecret}"));
        Assert.IsNotNull(reloaded.Authenticate($"{keep}.{keepSecret}"));
        Assert.AreEqual(1, reloaded.RevokeAll());
        Assert.IsFalse(reloaded.IsActive(keep));
    }

    [TestMethod]
    public void DeviceNamesLoseControlCharactersAndAreCapped()
    {
        Assert.AreEqual("evil[2Jname", StateStore.CleanName("  evil\u001b[2J\r\nname\t "));
        Assert.AreEqual(60, StateStore.CleanName(new string('x', 200)).Length);
    }

    [TestMethod]
    public void DamagedSettingsFileStopsStartupWithoutBeingOverwritten()
    {
        string file = Path.Combine(_dir, "settings.json");
        File.WriteAllText(file, "{ not json");

        var error = Assert.ThrowsExactly<InvalidOperationException>(() => new StateStore(_dir));
        StringAssert.Contains(error.Message, "settings.json");
        Assert.AreEqual("{ not json", File.ReadAllText(file));
    }
}
