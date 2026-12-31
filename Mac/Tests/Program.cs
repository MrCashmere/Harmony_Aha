global using System.Net;
global using System.Security.Cryptography;
global using System.Text;
global using System.Text.Json;
global using CommShare.Mac;
global using HwCommShare.Independent;
global using static Check;

internal static class Check
{
    internal static readonly List<(string Label, Func<Task> Body)> All = [];
    internal static void Case(string label, Func<Task> body) => All.Add((label, body));
    internal static void Test(string label, Action body) => Case(label, () => { body(); return Task.CompletedTask; });
    internal static void That(bool actual, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(actual))] string? expression = null)
    {
        if (!actual)
            throw new Exception("Expected " + expression);
    }
    internal static T Reject<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T e) { return e; }
        throw new Exception("Expected " + typeof(T).Name);
    }
    internal static async Task<T> RejectAsync<T>(Func<Task> action) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T e) { return e; }
        throw new Exception("Expected " + typeof(T).Name);
    }
    internal static async Task<int> Main(string[] args)
    {
        RadioTests.Add();
        GroupTests.Add();
        ChannelTests.Add();
        ObservationTests.Add();
        PhoneInvitationTests.Add();
        Integration.AddSignalGate();
        InboundPolicyTests.Add();
        NetworkTests.Add();
        HandoffTests.Add();
        AddressTests.Add();
        RouteTests.Add();
        TemporaryChangeTests.Add();
        TrustTests.Add();
        AuthenticationTests.Add();
        PairingTests.Add();
        if (args.Contains("Integration"))
            Integration.Add();
        if (args.Contains("Isolated"))
            Integration.AddIsolated();
        if (args.Contains("SlowApproval"))
            Integration.AddSlowApproval();
        if (args.Contains("SlowSignal"))
            Integration.AddSlowSignal();
        if (args.Contains("SlowChannel"))
            Integration.AddSlowChannel();
        if (args.Contains("NativeRadio"))
            NativeRadioTests.Add();
        var selected = All.Where(x => args.Length == 0 || args.Any(s => x.Label.Contains(s, StringComparison.OrdinalIgnoreCase))).ToList();
        int failed = 0;
        foreach (var (label, body) in selected)
        {
            try
            {
                await body().WaitAsync(TimeSpan.FromSeconds(label.StartsWith("SlowChannel /", StringComparison.Ordinal) ? 80 : 20));
                Console.WriteLine("PASS  " + label);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"FAIL  {label}\n{e}");
                failed++;
            }
        }
        Console.WriteLine($"Core  {selected.Count - failed}/{selected.Count} passed");
        return failed == 0 && selected.Count > 0 ? 0 : 1;
    }
}

internal sealed class MemoryVault : ISecretStore
{
    public readonly Dictionary<Slot, byte[]> Data = [];
    public bool Unwritable;
    public byte[]? Last;
    public byte[]? Read(Slot slot) => Last = Data.GetValueOrDefault(slot)?.ToArray();
    public void Save(Slot slot, byte[] bytes)
    {
        Last = bytes;
        if (Unwritable)
            throw new ShareException(Fault.Keychain);
        Data[slot] = bytes.ToArray();
    }
    public void Delete(Slot slot) => Data.Remove(slot);
}
internal static class Fixture
{
    public static readonly Phone Phone = new("02:10:20:AA:BB:CC", "Mate 测试");
    internal static LocalIdentity Identity() => new(1, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), Guid.NewGuid().ToString("D"), DateTimeOffset.UtcNow);
    internal static PairProfile Pair()
    {
        var id = Identity();
        return new(Phone, id, new(1, IndependentBindingStore.EcSpekeProtocol, "sample", "local", "owner",
            id.DeviceId, RandomNumberGenerator.GetBytes(32), new byte[32], "peer"u8.ToArray(), new byte[32], 0, new string('B', 64), DateTimeOffset.UtcNow));
    }
}
