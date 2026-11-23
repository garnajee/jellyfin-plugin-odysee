using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Security;

/// <summary>Conduite à tenir quand un fichier de clé existe mais est illisible.</summary>
public enum CorruptKeyPolicy
{
    /// <summary>Ne jamais régénérer : la clé reste indisponible jusqu'à l'intervention de l'administrateur.
    /// Obligatoire pour une clé dont dépendent des données persistées (clé d'identité des éléments).</summary>
    Fail = 0,

    /// <summary>Régénérer avec un avertissement (clé dont la perte n'invalide que des données éphémères).</summary>
    Regenerate,
}

/// <summary>Issue du chargement d'une clé.</summary>
public enum KeyLoadStatus
{
    /// <summary>Clé indisponible (erreur d'entrée-sortie ou de droits).</summary>
    Unavailable = 0,

    /// <summary>Clé existante, lue.</summary>
    Loaded,

    /// <summary>Clé absente, créée.</summary>
    Created,

    /// <summary>Clé illisible, remplacée (politique <see cref="CorruptKeyPolicy.Regenerate"/>).</summary>
    Regenerated,

    /// <summary>Clé illisible, laissée en place et indisponible (politique <see cref="CorruptKeyPolicy.Fail"/>).</summary>
    Corrupt,
}

/// <summary>
/// Résultat du chargement d'une clé. <see cref="ToString"/> ne révèle jamais la clé.
/// </summary>
public sealed class KeyLoadResult
{
    private readonly byte[]? _key;

    internal KeyLoadResult(KeyLoadStatus status, byte[]? key)
    {
        Status = status;
        _key = key;
    }

    /// <summary>Gets l'issue du chargement.</summary>
    public KeyLoadStatus Status { get; }

    /// <summary>Gets la clé (null si indisponible). Ne jamais la journaliser.</summary>
    /// <remarks>Conversion explicite : un <c>byte[]</c> null converti implicitement donnerait une mémoire vide NON
    /// nulle (opérateur implicite de <see cref="ReadOnlyMemory{T}"/> appliqué au littéral null).</remarks>
    public ReadOnlyMemory<byte>? Key => _key is null ? (ReadOnlyMemory<byte>?)null : new ReadOnlyMemory<byte>(_key);

    /// <summary>Gets a value indicating whether la clé est utilisable.</summary>
    public bool IsAvailable => _key is not null;

    /// <inheritdoc />
    public override string ToString() => "KeyLoadResult(" + Status.ToString() + ")";
}

/// <summary>
/// Magasin des secrets du plugin, hors de la configuration (audit F6, ADR-004 §3, ADR-006 §2) :
/// fichiers <c>DataPath/odysee/keys/&lt;nom&gt;.key</c> en 0600 dans un dossier 0700.
/// </summary>
public interface IPluginKeyStore
{
    /// <summary>
    /// Charge une clé de 32 octets, ou la crée si elle est absente. Le résultat est mis en mémoire pour la durée du
    /// processus.
    /// </summary>
    /// <param name="name">Nom de la clé (<c>[a-z0-9-]{1,32}</c>).</param>
    /// <param name="corruptPolicy">Conduite si le fichier existe mais est illisible.</param>
    /// <returns>Le résultat.</returns>
    KeyLoadResult GetOrCreateKey(string name, CorruptKeyPolicy corruptPolicy);

    /// <summary>
    /// Remplace une clé par une clé neuve (action explicite de l'administrateur, ADR-002 §1 a). L'ancien fichier, s'il
    /// existe, est conservé sous un autre nom (<c>&lt;nom&gt;.key.replaced-AAAAMMJJhhmmss</c>, droits inchangés) pour
    /// permettre de le restaurer à la main ; la nouvelle clé est écrite de façon atomique en 0600.
    /// </summary>
    /// <param name="name">Nom de la clé.</param>
    /// <returns>Le résultat (clé neuve), ou une clé indisponible si l'écriture échoue.</returns>
    KeyLoadResult ReplaceKey(string name);

    /// <summary>
    /// Indique si le fichier d'une clé existe, sans le lire ni le créer (contrôles de la clé d'identité, ADR-002 §1 a).
    /// </summary>
    /// <param name="name">Nom de la clé.</param>
    /// <returns>Vrai si le fichier existe.</returns>
    bool KeyFileExists(string name);

    /// <summary>
    /// Donne la génération courante des secrets d'un utilisateur (0 par défaut). Prévu pour la phase 5 : incrémenter
    /// la génération révoque tout ce qui a été dérivé ou chiffré avec la génération précédente (audit M6).
    /// </summary>
    /// <param name="userId">Utilisateur Jellyfin.</param>
    /// <returns>La génération.</returns>
    int GetUserGeneration(Guid userId);

    /// <summary>
    /// Incrémente et persiste la génération des secrets d'un utilisateur.
    /// </summary>
    /// <param name="userId">Utilisateur Jellyfin.</param>
    /// <returns>La nouvelle génération.</returns>
    int AdvanceUserGeneration(Guid userId);
}

/// <summary>
/// Implémentation sur disque de <see cref="IPluginKeyStore"/>.
/// </summary>
/// <remarks>
/// Entrées-sorties synchrones assumées : chaque clé est lue une seule fois (32 octets), au démarrage ou au premier
/// usage, puis gardée en mémoire. Écriture atomique : fichier temporaire créé en 0600 (<c>UnixCreateMode</c>, jamais
/// de <c>chmod</c> après coup), vidé sur disque, puis renommé.
/// </remarks>
public sealed partial class PluginKeyStore : IPluginKeyStore
{
    /// <summary>Taille des clés, en octets.</summary>
    public const int KeySize = 32;

    private const string GenerationsFileName = "user-generations.json";
    private const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode FileMode600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly string _pluginDirectory;
    private readonly string _keysDirectory;
    private readonly ILogger<PluginKeyStore> _logger;
    private readonly object _lock = new();
    private readonly Dictionary<string, KeyLoadResult> _keys = new(StringComparer.Ordinal);
    private Dictionary<string, int>? _generations;

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginKeyStore"/> class.
    /// </summary>
    /// <param name="applicationPaths">Chemins du serveur (<c>DataPath</c>).</param>
    /// <param name="logger">Journal.</param>
    public PluginKeyStore(IApplicationPaths applicationPaths, ILogger<PluginKeyStore> logger)
        : this(Path.Combine((applicationPaths ?? throw new ArgumentNullException(nameof(applicationPaths))).DataPath, "odysee"), logger)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginKeyStore"/> class (tests).
    /// </summary>
    /// <param name="pluginDirectory">Dossier de données du plugin (<c>DataPath/odysee</c>).</param>
    /// <param name="logger">Journal.</param>
    internal PluginKeyStore(string pluginDirectory, ILogger<PluginKeyStore> logger)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginDirectory);
        _pluginDirectory = pluginDirectory;
        _keysDirectory = Path.Combine(pluginDirectory, "keys");
        _logger = logger;
    }

    /// <inheritdoc />
    public KeyLoadResult GetOrCreateKey(string name, CorruptKeyPolicy corruptPolicy)
    {
        if (string.IsNullOrEmpty(name) || !KeyNameRegex().IsMatch(name))
        {
            throw new ArgumentException("Nom de clé invalide.", nameof(name));
        }

        lock (_lock)
        {
            if (_keys.TryGetValue(name, out var cached) && cached.IsAvailable)
            {
                return cached;
            }

            var result = Load(name, corruptPolicy);
            _keys[name] = result;
            return result;
        }
    }

    /// <inheritdoc />
    public KeyLoadResult ReplaceKey(string name)
    {
        if (string.IsNullOrEmpty(name) || !KeyNameRegex().IsMatch(name))
        {
            throw new ArgumentException("Nom de clé invalide.", nameof(name));
        }

        lock (_lock)
        {
            var path = Path.Combine(_keysDirectory, name + ".key");
            try
            {
                EnsureDirectories();
                if (File.Exists(path))
                {
                    var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
                    File.Move(path, path + ".replaced-" + stamp, overwrite: true);
                }

                var fresh = RandomNumberGenerator.GetBytes(KeySize);
                WriteAtomically(path, fresh, overwrite: false);
                var result = new KeyLoadResult(KeyLoadStatus.Created, fresh);
                _keys[name] = result;
                _logger.LogWarning("Clé {KeyName} remplacée à la demande de l'administrateur ; l'ancien fichier est conservé.", name);
                return result;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogError("Clé {KeyName} non remplacée ({ErrorType}).", name, ex.GetType().Name);
                var failed = new KeyLoadResult(KeyLoadStatus.Unavailable, null);
                _keys.Remove(name);
                return failed;
            }
        }
    }

    /// <inheritdoc />
    public bool KeyFileExists(string name)
    {
        if (string.IsNullOrEmpty(name) || !KeyNameRegex().IsMatch(name))
        {
            throw new ArgumentException("Nom de clé invalide.", nameof(name));
        }

        try
        {
            return File.Exists(Path.Combine(_keysDirectory, name + ".key"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true; // illisible : par prudence, ne jamais conclure à une absence
        }
    }

    /// <inheritdoc />
    public int GetUserGeneration(Guid userId)
    {
        lock (_lock)
        {
            return LoadGenerations().GetValueOrDefault(UserKey(userId));
        }
    }

    /// <inheritdoc />
    public int AdvanceUserGeneration(Guid userId)
    {
        lock (_lock)
        {
            var generations = LoadGenerations();
            var key = UserKey(userId);
            var next = checked(generations.GetValueOrDefault(key) + 1);
            var updated = new Dictionary<string, int>(generations, StringComparer.Ordinal) { [key] = next };
            EnsureDirectories();
            WriteAtomically(Path.Combine(_keysDirectory, GenerationsFileName), JsonSerializer.SerializeToUtf8Bytes(updated), overwrite: true);
            _generations = updated;
            return next;
        }
    }

    private static string UserKey(Guid userId) => userId.ToString("N", CultureInfo.InvariantCulture);

    private KeyLoadResult Load(string name, CorruptKeyPolicy corruptPolicy)
    {
        var path = Path.Combine(_keysDirectory, name + ".key");
        try
        {
            EnsureDirectories();
            if (File.Exists(path))
            {
                byte[]? existing = null;
                try
                {
                    existing = File.ReadAllBytes(path);
                }
                catch (IOException)
                {
                    existing = null;
                }

                if (existing is { Length: KeySize })
                {
                    TightenFileMode(path);
                    return new KeyLoadResult(KeyLoadStatus.Loaded, existing);
                }

                if (corruptPolicy == CorruptKeyPolicy.Fail)
                {
                    _logger.LogError(
                        "Clé {KeyName} illisible : fichier conservé tel quel, aucune régénération. Intervention de l'administrateur requise (dossier keys du plugin).",
                        name);
                    return new KeyLoadResult(KeyLoadStatus.Corrupt, null);
                }

                var regenerated = RandomNumberGenerator.GetBytes(KeySize);
                WriteAtomically(path, regenerated, overwrite: true);
                _logger.LogWarning("Clé {KeyName} illisible : régénérée.", name);
                return new KeyLoadResult(KeyLoadStatus.Regenerated, regenerated);
            }

            var created = RandomNumberGenerator.GetBytes(KeySize);
            if (!WriteAtomically(path, created, overwrite: false))
            {
                // Créée entre-temps par un autre appelant : on relit au lieu d'écraser.
                var raced = File.ReadAllBytes(path);
                return raced.Length == KeySize
                    ? new KeyLoadResult(KeyLoadStatus.Loaded, raced)
                    : new KeyLoadResult(KeyLoadStatus.Corrupt, null);
            }

            _logger.LogInformation("Clé {KeyName} créée.", name);
            return new KeyLoadResult(KeyLoadStatus.Created, created);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError("Clé {KeyName} indisponible ({ErrorType}).", name, ex.GetType().Name);
            return new KeyLoadResult(KeyLoadStatus.Unavailable, null);
        }
    }

    private Dictionary<string, int> LoadGenerations()
    {
        if (_generations is not null)
        {
            return _generations;
        }

        var path = Path.Combine(_keysDirectory, GenerationsFileName);
        if (!File.Exists(path))
        {
            _generations = new Dictionary<string, int>(StringComparer.Ordinal);
            return _generations;
        }

        try
        {
            _generations = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllBytes(path))
                ?? throw new InvalidDataException();
            return _generations;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException)
        {
            // Pas de remise à zéro silencieuse : elle ressusciterait des secrets révoqués.
            throw new InvalidOperationException("Fichier des générations de secrets illisible.", ex);
        }
    }

    private void EnsureDirectories()
    {
        foreach (var directory in new[] { _pluginDirectory, _keysDirectory })
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(directory);
                continue;
            }

            // Mode fixé à la création (pas de fenêtre en droits larges), puis resserré si le dossier existait déjà.
            Directory.CreateDirectory(directory, DirectoryMode);
            if ((File.GetUnixFileMode(directory) & ~DirectoryMode) != 0)
            {
                File.SetUnixFileMode(directory, DirectoryMode);
            }
        }
    }

    private static void TightenFileMode(string path)
    {
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & ~FileMode600) != 0)
        {
            File.SetUnixFileMode(path, FileMode600);
        }
    }

    /// <summary>Écrit un fichier de façon atomique. Faux si <paramref name="overwrite"/> est faux et que la cible existe.</summary>
    private static bool WriteAtomically(string path, byte[] content, bool overwrite)
        => AtomicFile.Write(path, content, overwrite);

    [GeneratedRegex(@"^[a-z0-9-]{1,32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyNameRegex();
}
