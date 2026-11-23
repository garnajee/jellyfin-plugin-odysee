using System;
using System.Linq;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Catalog;

/// <summary>ADR-002 V1 bis : contrôles de la clé d'identité (jamais de régénération silencieuse).</summary>
public class ItemIdentityProviderTests
{
    private static readonly byte[] _key = FakeKeyStore.KeyFor("identity");
    private static readonly string _check = ItemIdentity.ComputeCheckValue(_key);

    private readonly FakeKeyStore _store = new();
    private readonly FakeCensus _census = new();
    private readonly FakeConfigurationAccessor _config = new();
    private readonly RecentErrors _errors = new();

    private ItemIdentityProvider Create()
        => new(_store, _census, _config, _errors, NullLogger<ItemIdentityProvider>.Instance);

    private static StoredOdyseeItem Item(string claimId, byte[]? key = null)
        => new(ItemIdentity.ComputeItemExternalId(key ?? _key, claimId), claimId);

    private static string ClaimN(int n) => n.ToString("x40", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void FirstStart_NoKey_NoItems_NoCheckValue_CreatesTheKeyAndWritesTheCheckValue()
    {
        _store.FileExists = false;
        var provider = Create();
        Assert.True(provider.IsAvailable);
        Assert.Equal(_check, _config.Current.IdentityCheckValue);
        Assert.Equal(1, _store.CreateCalls);
        Assert.Equal("identity", _store.Requested.Single());
        Assert.Equal(ItemIdentity.ComputeItemExternalId(_key, Claims.FreeId), provider.GetItemExternalId(Claims.FreeId));
        Assert.Empty(_errors.Snapshot());
    }

    [Fact]
    public void MissingKey_WithNewFormatItems_DisablesTheChannel_AndNeverCreatesAKey()
    {
        _store.FileExists = false;
        _census.Items.Add(Item(Claims.FreeId));
        var provider = Create();
        Assert.False(provider.IsAvailable);
        Assert.Equal(0, _store.CreateCalls);
        Assert.Empty(_config.Current.IdentityCheckValue);
        Assert.Throws<InvalidOperationException>(() => provider.GetItemExternalId(Claims.FreeId));
        var error = Assert.Single(_errors.Snapshot());
        Assert.Equal("identity-key", error.Kind);
    }

    [Fact]
    public void MissingKey_WithAConfiguredCheckValue_DisablesTheChannel()
    {
        _store.FileExists = false;
        _config.Current.IdentityCheckValue = _check;
        Assert.False(Create().IsAvailable);
        Assert.Equal(0, _store.CreateCalls);
        Assert.Single(_errors.Snapshot());
    }

    [Fact]
    public void PrototypeItems_With40HexExternalIds_NeverTriggerTheMissingKeyAlert()
    {
        _store.FileExists = false;
        _census.Items.Add(new StoredOdyseeItem(Claims.FreeId, Claims.FreeId));
        _census.Items.Add(new StoredOdyseeItem(ClaimN(7), ClaimN(7)));
        var provider = Create();
        Assert.True(provider.IsAvailable);
        Assert.Equal(1, _store.CreateCalls);
        Assert.Empty(_errors.Snapshot());
    }

    [Fact]
    public void ExistingKey_WithoutCheckValue_AndConsistentItems_WritesTheCheckValue()
    {
        _census.Items.Add(Item(Claims.FreeId));
        var provider = Create();
        Assert.True(provider.IsAvailable);
        Assert.Equal(_check, _config.Current.IdentityCheckValue);
        Assert.Equal(1, _config.Writes);
    }

    [Fact]
    public void ExistingKey_WithMatchingCheckValue_IsAvailable_AndWritesNothing()
    {
        _config.Current.IdentityCheckValue = _check;
        Assert.True(Create().IsAvailable);
        Assert.Equal(0, _config.Writes);
    }

    [Fact]
    public void DifferentCheckValue_DisablesTheChannel()
    {
        _config.Current.IdentityCheckValue = "0000000000000000";
        var provider = Create();
        Assert.False(provider.IsAvailable);
        Assert.Equal("0000000000000000", _config.Current.IdentityCheckValue);
        Assert.Contains("contrôle", provider.DisabledReason, StringComparison.Ordinal);
    }

    [Fact]
    public void InconsistentSample_DisablesTheChannel()
    {
        var other = Enumerable.Range(100, 32).Select(i => (byte)i).ToArray();
        for (var i = 0; i < 3; i++)
        {
            _census.Items.Add(Item(ClaimN(i + 1)));
        }

        _census.Items.Add(Item(ClaimN(50), other));
        Assert.False(Create().IsAvailable);
        Assert.Single(_errors.Snapshot());
    }

    [Fact]
    public void OnlyFiveItemsAreSampled()
    {
        var other = Enumerable.Range(100, 32).Select(i => (byte)i).ToArray();
        for (var i = 0; i < 5; i++)
        {
            _census.Items.Add(Item(ClaimN(i + 1)));
        }

        _census.Items.Add(Item(ClaimN(99), other)); // 6e élément : hors échantillon
        Assert.True(Create().IsAvailable);
    }

    [Theory]
    [InlineData(KeyLoadStatus.Corrupt)]
    [InlineData(KeyLoadStatus.Unavailable)]
    public void UnreadableKey_DisablesTheChannel_WithFailPolicy(KeyLoadStatus status)
    {
        _store.NextStatus = status;
        var provider = Create();
        Assert.False(provider.IsAvailable);
        Assert.Throws<InvalidOperationException>(() => provider.GetItemExternalId(Claims.FreeId));
        Assert.Single(_errors.Snapshot());
    }

    [Fact]
    public void UnreadableDatabase_IsNeverTakenForAnEmptyOne_AndIsRetriedLater()
    {
        _store.FileExists = false;
        _census.Throw = true;
        var provider = Create();
        Assert.False(provider.IsAvailable);
        Assert.Equal(0, _store.CreateCalls);
        Assert.Empty(_errors.Snapshot());

        _census.Throw = false;
        Assert.True(provider.IsAvailable);
        Assert.Equal(1, _store.CreateCalls);
    }

    [Fact]
    public void Verdict_IsComputedOnce_AndNothingRunsAtConstruction()
    {
        var provider = Create();
        Assert.Equal(0, _census.Calls);
        Assert.True(provider.IsAvailable);
        Assert.True(provider.IsAvailable);
        Assert.Equal(1, _census.Calls);
    }

    // --- Réinitialisation explicite (ADR-006 V8, ADR-002 §1 a) ---

    [Fact]
    public void Reset_IsRefused_WhenTheKeyIsHealthy()
    {
        var provider = Create();
        Assert.True(provider.IsAvailable);
        Assert.Equal(IdentityResetOutcome.NotNeeded, provider.AcceptNewKey());
        Assert.Equal(0, _store.ReplaceCalls);
    }

    [Fact]
    public void Reset_IsRefused_WhileTheChecksCouldNotRun()
    {
        _census.Throw = true;
        var provider = Create();
        Assert.True(provider.GetStatus().Pending);
        Assert.Equal(IdentityResetOutcome.NotReady, provider.AcceptNewKey());
        Assert.Equal(0, _store.ReplaceCalls);
    }

    [Fact]
    public void Reset_AfterAMissingKey_ReEnablesTheChannel_WithANewKey_AndSurvivesARestart()
    {
        _store.FileExists = false;
        _census.Items.Add(Item(Claims.FreeId));
        var provider = Create();
        Assert.False(provider.IsAvailable);
        Assert.False(string.IsNullOrEmpty(provider.GetStatus().Reason));

        Assert.Equal(IdentityResetOutcome.Accepted, provider.AcceptNewKey());
        Assert.True(provider.IsAvailable);
        Assert.Equal(1, _store.ReplaceCalls);
        var newCheck = _config.Current.IdentityCheckValue;
        Assert.NotEqual(_check, newCheck);
        Assert.Equal(newCheck, _config.Current.IdentityResetAcceptedValue);
        Assert.NotEqual(ItemIdentity.ComputeItemExternalId(_key, Claims.FreeId), provider.GetItemExternalId(Claims.FreeId));

        // Redémarrage avant le listage qui purge les éléments de l'ancienne clé : le canal reste actif.
        Assert.True(Create().IsAvailable);
        Assert.Equal(1, _store.ReplaceCalls);
        Assert.Contains(_errors.Snapshot(), e => e.Operation == "admin.reset");
    }

    [Fact]
    public void WithoutAReset_ItemsOfAnotherKey_StillDisableTheChannel()
    {
        _config.Current.IdentityCheckValue = _check;
        _census.Items.Add(Item(Claims.FreeId, new byte[32]));
        Assert.False(Create().IsAvailable);
    }

    [Fact]
    public void AnAcceptedResetOfAnotherKey_DoesNotExcuseACheckValueMismatch()
    {
        _config.Current.IdentityCheckValue = "0000000000000000";
        _config.Current.IdentityResetAcceptedValue = _check;
        Assert.False(Create().IsAvailable);
    }
}
