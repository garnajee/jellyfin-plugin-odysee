using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Architecture;

/// <summary>
/// ADR-001 §2: no implementation calls <c>get</c>, <c>purchase_create</c> or any write method listed
/// as forbidden (api-inventory §1). Checked on all string literals of the assembly (<c>ldstr</c>).
/// </summary>
public class ForbiddenCallsTests
{
    /// <summary>Forbidden JSON-RPC methods and API paths (api-inventory §1, "Forbidden for the plugin"), plus "get".</summary>
    private static readonly string[] _forbidden =
    [
        "get", "purchase_create", "support_create", "wallet_send", "customer/tip", "comment.Create", "reaction/react",
        "subscription/new", "subscription/delete", "preference_set", "sync/set", "sync_apply", "file/view",
        "membership_v2/subscribe", "channel_sign", "stream_cost_estimate", "wallet_",
    ];

    private static IEnumerable<string> AllLiterals()
        => IlInspector.PluginAssembly.GetTypes()
            .SelectMany(IlInspector.DeclaredMethods)
            .SelectMany(IlInspector.Instructions)
            .Select(i => i.Operand)
            .OfType<string>();

    [Fact]
    public void Assembly_ContainsSomeLiterals()
        => Assert.Contains("claim_search", AllLiterals());

    [Fact]
    public void NoForbiddenOdyseeMethod_AppearsAsALiteral()
    {
        var literals = AllLiterals().ToList();
        foreach (var forbidden in _forbidden)
        {
            if (forbidden.EndsWith('_'))
            {
                Assert.DoesNotContain(literals, l => l.Contains(forbidden, StringComparison.Ordinal));
                continue;
            }

            Assert.DoesNotContain(forbidden, literals);
            Assert.DoesNotContain(literals, l => l.Contains("\"" + forbidden + "\"", StringComparison.Ordinal)
                                                 || l.Contains("m=" + forbidden, StringComparison.Ordinal)
                                                 || (forbidden.Contains('/', StringComparison.Ordinal) && l.Contains(forbidden, StringComparison.Ordinal)));
        }
    }
}
