using System.Reflection;
using System.Runtime.CompilerServices;
using Hostdeck.Security;
using Xunit;

// Store, Vault and SyncService are static: one test at a time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Hostdeck.Tests;

/// <summary>
/// The app keeps its state in static classes under HOSTDECK_HOME, so the tests share one throwaway home (never the
/// real %APPDATA%\Hostdeck) and each starts from an empty config without a vault.
/// </summary>
static class TestHome
{
    public static readonly string Dir = Path.Combine(Path.GetTempPath(), "Hostdeck.Tests", Guid.NewGuid().ToString("N"));

    [ModuleInitializer]
    internal static void Init()
    {
        Directory.CreateDirectory(Dir);
        Environment.SetEnvironmentVariable("HOSTDECK_HOME", Dir);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(Dir, recursive: true); }
            catch (IOException) { }
        };
    }

    /// <summary>Empty config, no vault, no sync state.</summary>
    public static void Reset()
    {
        ForgetVault();
        foreach (var f in Directory.EnumerateFiles(Dir)) File.Delete(f);
        File.WriteAllText(Path.Combine(Dir, "config.json"), "{}");
        Store.Load();
    }

    /// <summary>Locks the vault and drops its cached header, as if the app started again (vault.json stays).</summary>
    public static void ForgetVault()
    {
        Vault.Lock();
        typeof(Vault).GetField("file", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, null);
    }

    public static string VaultFile => Path.Combine(Dir, "vault.json");
}
