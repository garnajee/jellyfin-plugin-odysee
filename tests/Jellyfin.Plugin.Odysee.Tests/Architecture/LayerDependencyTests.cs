using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using Jellyfin.Plugin.Odysee.Domain;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Architecture;

/// <summary>
/// ADR-001 §1 et « Vérification » : dépendances entre couches, vues dans l'IL (signatures ET corps de méthodes).
/// </summary>
public class LayerDependencyTests
{
    private const string Root = "Jellyfin.Plugin.Odysee";

    /// <summary>Couches autorisées pour chaque couche (table ADR-001 §1).</summary>
    private static readonly Dictionary<string, string[]> _allowed = new(StringComparer.Ordinal)
    {
        ["Odysee.Abstractions"] = [],
        ["Domain"] = ["Odysee.Abstractions"],
        ["Security"] = [],
        ["Caching"] = [],
        // Écart nommé n° 2 : RecentErrors nettoie ses messages par LogRedactor (ADR-006 §3).
        ["Diagnostics"] = ["Security"],
        ["Configuration"] = [],
        ["Odysee.Http"] = ["Odysee.Abstractions", "Domain", "Security", "Diagnostics", "Caching", "Configuration", string.Empty],
        ["Catalog"] = ["Domain", "Odysee.Abstractions", "Configuration", "Security", "Diagnostics", "Caching", string.Empty],
        ["Search"] = ["Catalog", "Domain", "Odysee.Abstractions", "Configuration", "Security", "Diagnostics", "Caching", string.Empty],
        ["Playback"] = ["Domain", "Security", "Caching", "Odysee.Abstractions", "Configuration", "Diagnostics", string.Empty],
        ["Images"] = ["Security", "Caching", "Odysee.Abstractions", "Configuration", "Diagnostics", string.Empty],
        ["Auth"] = ["Security", "Odysee.Abstractions", "Configuration", "Diagnostics", string.Empty],
        ["Admin"] = ["Diagnostics", "Caching", "Configuration", "Security", string.Empty],
    };

    /// <summary>
    /// Écarts nommés (couche source → type cible). Les écarts « prototype » disparaissent avec le lot indiqué ; le
    /// test échoue si un écart listé n'existe plus, pour forcer le nettoyage de cette liste.
    /// </summary>
    private static readonly (string SourceLayer, string TargetType, string Reason)[] _namedExceptions =
    [
        ("Odysee.Abstractions", Root + ".Domain.VerifiedFreeClaim", "écart n° 1 : IOdyseeStreamLocator n'accepte que VerifiedFreeClaim (ADR-001 §2)"),
        ("Catalog", Root + ".Playback.DynamicSourceFactory", "écart n° 3 : OdyseeChannel délègue le rappel dynamique IRequiresMediaInfoCallback (ADR-003 §2)"),
        ("Playback", Root + ".Catalog.OdyseeItemLookup", "écart n° 4 : identification d'un élément Odysee par son ChannelId (ADR-003 §3a étape 0, RS-F6)"),
        ("Images", Root + ".Catalog.OdyseeItemLookup", "écart n° 5 : élément Odysee = ChannelId parmi les canaux privés, portée de son emplacement (ADR-002 §9)"),
    ];

    /// <summary>Espaces de noms externes interdits aux couches pures.</summary>
    private static readonly string[] _forbiddenForPure =
    [
        "MediaBrowser.", "Jellyfin.Data", "Jellyfin.Database", "Jellyfin.Extensions", "Microsoft.AspNetCore.",
        "Microsoft.Extensions.", "System.Net.Http", "System.IO",
    ];

    /// <summary>Types de la racine utilisables par les couches non pures (constantes partagées).</summary>
    private static readonly string[] _sharedRootTypes = [Root + ".OdyseeConstants"];

    public static string LayerOf(Type type)
    {
        var ns = type.Namespace ?? string.Empty;
        if (ns == Root)
        {
            return string.Empty;
        }

        var relative = ns[(Root.Length + 1)..];
        return relative.StartsWith("Odysee.", StringComparison.Ordinal)
            ? string.Join('.', relative.Split('.').Take(2))
            : relative.Split('.')[0];
    }

    [Fact]
    public void EveryPluginNamespace_BelongsToAKnownLayer()
    {
        foreach (var type in IlInspector.PluginTypes())
        {
            var layer = LayerOf(type);
            Assert.True(layer.Length == 0 || _allowed.ContainsKey(layer), type.FullName + " : couche inconnue « " + layer + " »");
        }
    }

    [Fact]
    public void Layers_OnlyDependOnAllowedLayers()
    {
        var violations = new List<string>();
        var usedExceptions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in IlInspector.PluginTypes())
        {
            var source = LayerOf(type);
            if (source.Length == 0)
            {
                continue; // racine de composition : peut tout référencer
            }

            foreach (var target in IlInspector.ReferencedTypes(type).Where(IsPluginType))
            {
                var targetLayer = LayerOf(target);
                if (targetLayer == source)
                {
                    continue;
                }

                var targetName = OuterMost(target).FullName!;
                var exception = _namedExceptions.FirstOrDefault(e => e.SourceLayer == source && e.TargetType == targetName);
                if (exception.Reason is not null)
                {
                    usedExceptions.Add(source + "→" + targetName);
                    continue;
                }

                var allowedHere = _allowed[source];
                var ok = targetLayer.Length == 0
                    ? allowedHere.Contains(string.Empty) && _sharedRootTypes.Contains(targetName)
                    : allowedHere.Contains(targetLayer);
                if (!ok)
                {
                    violations.Add(type.FullName + " (" + source + ") → " + target.FullName + " (" + (targetLayer.Length == 0 ? "racine" : targetLayer) + ")");
                }
            }
        }

        Assert.True(violations.Count == 0, "Dépendances interdites :\n" + string.Join('\n', violations.Distinct().Order(StringComparer.Ordinal)));
        var stale = _namedExceptions.Where(e => !usedExceptions.Contains(e.SourceLayer + "→" + e.TargetType)).Select(e => e.TargetType).ToList();
        Assert.True(stale.Count == 0, "Écarts nommés devenus inutiles (à retirer) : " + string.Join(", ", stale));
    }

    [Theory]
    [InlineData("Domain")]
    [InlineData("Odysee.Abstractions")]
    public void PureLayers_DoNotReferenceHostOrIo(string layer)
    {
        var violations = new List<string>();
        foreach (var type in IlInspector.PluginTypes().Where(t => LayerOf(t) == layer))
        {
            foreach (var target in IlInspector.ReferencedTypes(type))
            {
                var ns = target.Namespace ?? string.Empty;
                if (_forbiddenForPure.Any(f => ns.StartsWith(f, StringComparison.Ordinal) || ns == f.TrimEnd('.')))
                {
                    violations.Add(type.FullName + " → " + target.FullName);
                }
            }
        }

        Assert.True(violations.Count == 0, "Références interdites :\n" + string.Join('\n', violations.Distinct()));
    }

    [Fact]
    public void VerifiedFreeClaim_IsOnlyConstructedByTheGuard()
    {
        var constructors = typeof(VerifiedFreeClaim).GetConstructors(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
        var callers = new List<string>();
        foreach (var type in IlInspector.PluginAssembly.GetTypes())
        {
            foreach (var method in IlInspector.DeclaredMethods(type))
            {
                foreach (var (opCode, operand) in IlInspector.Instructions(method))
                {
                    if ((opCode == OpCodes.Newobj || opCode == OpCodes.Call || opCode == OpCodes.Ldftn) && operand is System.Reflection.ConstructorInfo ctor && constructors.Contains(ctor))
                    {
                        callers.Add(OuterMost(type).FullName + "." + method.Name);
                    }
                }
            }
        }

        Assert.NotEmpty(callers);
        Assert.All(callers, c => Assert.StartsWith(typeof(ClaimAccessGuard).FullName + ".", c, StringComparison.Ordinal));
    }

    [Fact]
    public void ClaimAccessDecision_IsOnlyConstructedByTheGuard()
    {
        var constructors = typeof(ClaimAccessDecision).GetConstructors(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        foreach (var type in IlInspector.PluginAssembly.GetTypes())
        {
            foreach (var method in IlInspector.DeclaredMethods(type))
            {
                foreach (var (opCode, operand) in IlInspector.Instructions(method))
                {
                    if (opCode == OpCodes.Newobj && operand is System.Reflection.ConstructorInfo ctor && constructors.Contains(ctor))
                    {
                        Assert.Equal(typeof(ClaimAccessGuard), OuterMost(type));
                    }
                }
            }
        }
    }

    private static bool IsPluginType(Type type)
        => type.Assembly == IlInspector.PluginAssembly && type.Namespace?.StartsWith(Root, StringComparison.Ordinal) == true;

    private static Type OuterMost(Type type)
    {
        while (type.DeclaringType is not null)
        {
            type = type.DeclaringType;
        }

        return type;
    }
}
