using System;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Security;

public sealed class PluginKeyStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "odysee-keystore-tests-" + Guid.NewGuid().ToString("N"));

    private string PluginDir => Path.Combine(_root, "odysee");

    private string KeysDir => Path.Combine(PluginDir, "keys");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void MissingKey_IsCreated_With32RandomBytes_AndReloadedIdentically()
    {
        var first = NewStore().GetOrCreateKey("identity", CorruptKeyPolicy.Fail);
        Assert.Equal(KeyLoadStatus.Created, first.Status);
        Assert.Equal(PluginKeyStore.KeySize, first.Key!.Value.Length);

        var second = NewStore().GetOrCreateKey("identity", CorruptKeyPolicy.Fail);
        Assert.Equal(KeyLoadStatus.Loaded, second.Status);
        Assert.True(first.Key.Value.Span.SequenceEqual(second.Key!.Value.Span));
        Assert.Equal(first.Key.Value.ToArray(), File.ReadAllBytes(Path.Combine(KeysDir, "identity.key")));
    }

    [Fact]
    public void ReplaceKey_WritesANewOwnerOnlyKey_KeepsTheOldFile_AndSurvivesAReload()
    {
        var store = NewStore();
        var old = File.Exists(Path.Combine(KeysDir, "identity.key")) ? null : store.GetOrCreateKey("identity", CorruptKeyPolicy.Fail).Key!.Value.ToArray();
        var replaced = store.ReplaceKey("identity");
        Assert.True(replaced.IsAvailable);
        Assert.NotEqual(old, replaced.Key!.Value.ToArray());
        Assert.Equal(replaced.Key.Value.ToArray(), File.ReadAllBytes(Path.Combine(KeysDir, "identity.key")));
        var kept = Assert.Single(Directory.GetFiles(KeysDir, "identity.key.replaced-*"));
        Assert.Equal(old, File.ReadAllBytes(kept));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(KeysDir, "identity.key")));
        }

        Assert.Equal(replaced.Key.Value.ToArray(), NewStore().GetOrCreateKey("identity", CorruptKeyPolicy.Fail).Key!.Value.ToArray());
        Assert.Throws<ArgumentException>(() => store.ReplaceKey("../x"));
    }

    [Fact]
    public void ReplaceKey_ReplacesACorruptKeyThatFailPolicyLeftInPlace()
    {
        var store = NewStore();
        Directory.CreateDirectory(KeysDir);
        File.WriteAllBytes(Path.Combine(KeysDir, "identity.key"), new byte[5]);
        Assert.Equal(KeyLoadStatus.Corrupt, store.GetOrCreateKey("identity", CorruptKeyPolicy.Fail).Status);
        Assert.True(store.ReplaceKey("identity").IsAvailable);
        Assert.Equal(PluginKeyStore.KeySize, File.ReadAllBytes(Path.Combine(KeysDir, "identity.key")).Length);
    }

    [Fact]
    public void DifferentNames_GiveDifferentKeys()
    {
        var store = NewStore();
        var a = store.GetOrCreateKey("identity", CorruptKeyPolicy.Fail).Key!.Value.ToArray();
        var b = store.GetOrCreateKey("playtoken", CorruptKeyPolicy.Regenerate).Key!.Value.ToArray();
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void FilesAndDirectories_HaveOwnerOnlyPermissions()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        NewStore().GetOrCreateKey("identity", CorruptKeyPolicy.Fail);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(KeysDir, "identity.key")));
        var dirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Assert.Equal(dirMode, File.GetUnixFileMode(KeysDir));
        Assert.Equal(dirMode, File.GetUnixFileMode(PluginDir));
        Assert.Empty(Directory.GetFiles(KeysDir, "*.tmp", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(KeysDir, ".*", SearchOption.AllDirectories));
    }

    [Fact]
    public void ExistingWideDirectory_IsTightened()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(KeysDir);
        File.SetUnixFileMode(KeysDir, (UnixFileMode)0b111_101_101); // 0755
        NewStore().GetOrCreateKey("identity", CorruptKeyPolicy.Fail);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(KeysDir));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(31)]
    [InlineData(33)]
    public void CorruptIdentityKey_IsNeverRegenerated(int length)
    {
        Directory.CreateDirectory(KeysDir);
        var path = Path.Combine(KeysDir, "identity.key");
        var corrupt = Enumerable.Range(0, length).Select(i => (byte)(i * 7)).ToArray();
        File.WriteAllBytes(path, corrupt);

        var result = NewStore().GetOrCreateKey("identity", CorruptKeyPolicy.Fail);

        Assert.Equal(KeyLoadStatus.Corrupt, result.Status);
        Assert.False(result.IsAvailable);
        Assert.Null(result.Key);
        Assert.Equal(corrupt, File.ReadAllBytes(path)); // fichier intact, pas de régénération

        // Le fournisseur d'identité refuse alors de calculer des Id (canal désactivé).
        var provider = new ItemIdentityProvider(NewStore(), new FakeCensus(), new FakeConfigurationAccessor(), new Jellyfin.Plugin.Odysee.Diagnostics.RecentErrors(), NullLogger<ItemIdentityProvider>.Instance);
        Assert.False(provider.IsAvailable);
        Assert.Equal(corrupt, File.ReadAllBytes(path));
    }

    [Fact]
    public void KeyFileExists_ReportsPresenceWithoutCreatingAnything()
    {
        var store = NewStore();
        Assert.False(store.KeyFileExists("identity"));
        Assert.False(Directory.Exists(KeysDir));
        store.GetOrCreateKey("identity", CorruptKeyPolicy.Fail);
        Assert.True(store.KeyFileExists("identity"));
        Assert.Throws<ArgumentException>(() => store.KeyFileExists("../x"));
    }

    [Fact]
    public void CorruptEphemeralKey_IsRegenerated_WhenAllowed()
    {
        Directory.CreateDirectory(KeysDir);
        var path = Path.Combine(KeysDir, "playtoken.key");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
        var result = NewStore().GetOrCreateKey("playtoken", CorruptKeyPolicy.Regenerate);
        Assert.Equal(KeyLoadStatus.Regenerated, result.Status);
        Assert.Equal(PluginKeyStore.KeySize, File.ReadAllBytes(path).Length);
    }

    [Theory]
    [InlineData("")]
    [InlineData("../evil")]
    [InlineData("Identity")]
    [InlineData("a/b")]
    public void InvalidKeyNames_AreRejected(string name)
        => Assert.Throws<ArgumentException>(() => NewStore().GetOrCreateKey(name, CorruptKeyPolicy.Fail));

    [Fact]
    public void ResultToString_NeverRevealsTheKey()
    {
        var result = NewStore().GetOrCreateKey("identity", CorruptKeyPolicy.Fail);
        Assert.Equal("KeyLoadResult(Created)", result.ToString());
    }

    [Fact]
    public void UserGenerations_StartAtZero_AndPersist()
    {
        var user = Guid.NewGuid();
        var other = Guid.NewGuid();
        var store = NewStore();
        Assert.Equal(0, store.GetUserGeneration(user));
        Assert.Equal(1, store.AdvanceUserGeneration(user));
        Assert.Equal(2, store.AdvanceUserGeneration(user));
        Assert.Equal(0, store.GetUserGeneration(other));

        var reloaded = NewStore();
        Assert.Equal(2, reloaded.GetUserGeneration(user));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(KeysDir, "user-generations.json")));
        }
    }

    [Fact]
    public void CorruptGenerationsFile_IsNotSilentlyReset()
    {
        Directory.CreateDirectory(KeysDir);
        File.WriteAllText(Path.Combine(KeysDir, "user-generations.json"), "{not json");
        Assert.Throws<InvalidOperationException>(() => NewStore().GetUserGeneration(Guid.NewGuid()));
    }

    private PluginKeyStore NewStore() => new(PluginDir, NullLogger<PluginKeyStore>.Instance);
}
