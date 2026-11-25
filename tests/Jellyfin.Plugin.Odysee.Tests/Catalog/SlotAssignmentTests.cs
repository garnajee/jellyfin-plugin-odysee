using System;
using System.Collections.Generic;
using System.Security.Claims;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Tests.Playback;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Catalog;

/// <summary>Revue sécurité v0.2, M3 : un emplacement n'est affecté que par la requête interactive d'un utilisateur autorisé.</summary>
public sealed class SlotAssignmentTests : IDisposable
{
    private static readonly Guid Alice = PrivateFixture.Owner;
    private static readonly Guid Bob = PrivateFixture.Other;
    private readonly TestSlots _slots = new(capacity: 4);
    private readonly HttpContextAccessor _http = new();
    private readonly Dictionary<Guid, User> _users = new();
    private readonly SlotAssignment _assignment;

    public SlotAssignmentTests()
    {
        _users[Alice] = NewUser("alice", Alice);
        _users[Bob] = NewUser("bob", Bob);
        var userManager = Proxy.Create<IUserManager>((method, args) => method.Name == "GetUserById" && args?[0] is Guid id ? _users.GetValueOrDefault(id) : null);
        _assignment = new SlotAssignment(_slots.ChannelDirectory, _http, new Lazy<IUserManager>(() => userManager));
    }

    public void Dispose() => _slots.Dispose();

    [Fact]
    public void BackgroundTasksAndOtherPrincipals_NeverAssignASlot()
    {
        _http.HttpContext = null; // tâche de fond, « Actualiser les chaînes »
        Assert.Null(_assignment.SlotFor(Alice));

        As(Bob); // requête d'un autre utilisateur (ou tâche lancée depuis sa requête) au nom d'Alice
        Assert.Null(_assignment.SlotFor(Alice));

        As(Guid.Empty); // clé API
        Assert.Null(_assignment.SlotFor(Alice));

        var unknown = Guid.NewGuid();
        As(unknown);
        Assert.Null(_assignment.SlotFor(unknown)); // utilisateur inexistant

        Assert.Equal(0, _slots.Store.GetStatus().Assigned);
    }

    [Fact]
    public void DisabledUser_GetsNoSlot_ButAnExistingSlotIsKept()
    {
        _users[Alice].SetPermission(PermissionKind.IsDisabled, true);
        As(Alice);
        Assert.Null(_assignment.SlotFor(Alice));

        _users[Alice].SetPermission(PermissionKind.IsDisabled, false);
        Assert.Equal(0, _assignment.SlotFor(Alice));
        _http.HttpContext = null;
        Assert.Equal(0, _assignment.SlotFor(Alice)); // déjà affecté : le sien, sans nouvelle affectation
    }

    [Fact]
    public void UserDisabledInOdysee_GetsNoSlot_EvenFromTheirOwnRequest_AndLosesAccessToAnExistingOne()
    {
        // v0.3.0: the path of the channel visibility and of the ody: search (SearchHost.SlotOf).
        _slots.Disabled.Add(Bob);
        As(Bob);
        Assert.Null(_assignment.SlotFor(Bob));
        Assert.Equal(0, _slots.Store.GetStatus().Assigned);

        As(Alice);
        Assert.Equal(0, _assignment.SlotFor(Alice));
        _slots.Disabled.Add(Alice);
        Assert.Null(_assignment.SlotFor(Alice)); // existing slot no longer usable (released and purged by the maintenance)
        Assert.Equal(0, _slots.Store.FindAssignedSlot(Alice));
    }

    [Fact]
    public void ChannelPolicy_IsRespected()
    {
        var bob = _users[Bob];
        bob.SetPermission(PermissionKind.EnableAllChannels, false);
        As(Bob);
        Assert.Null(_assignment.SlotFor(Bob)); // aucun canal autorisé

        bob.SetPreference(PreferenceKind.EnabledChannels, new[] { _slots.ChannelDirectory.ChannelId(2) });
        Assert.Equal(2, _assignment.SlotFor(Bob)); // seul l'emplacement dont le canal est autorisé

        var alice = _users[Alice];
        alice.SetPreference(PreferenceKind.BlockedChannels, new[] { _slots.ChannelDirectory.ChannelId(0) });
        As(Alice);
        Assert.Equal(1, _assignment.SlotFor(Alice)); // canal bloqué évité
    }

    private static User NewUser(string name, Guid id)
    {
        var user = new User(name, "default", "default") { Id = id };
        user.SetPermission(PermissionKind.EnableAllChannels, true);
        return user;
    }

    private void As(Guid user)
        => _http.HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(OdyseeConstants.UserIdClaimType, user.ToString("N")) }, "Test")),
        };
}
