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

/// <summary>Course of action when a key file exists but is unreadable.</summary>
public enum CorruptKeyPolicy
{
    /// <summary>Never regenerate: the key stays unavailable until the administrator intervenes.
    /// Mandatory for a key on which persisted data depends (identity key of the items).</summary>
    Fail = 0,

    /// <summary>Regenerate with a warning (key whose loss only invalidates ephemeral data).</summary>
    Regenerate,
}

/// <summary>Outcome of the loading of a key.</summary>
public enum KeyLoadStatus
{
    /// <summary>Key unavailable (input-output or permissions error).</summary>
    Unavailable = 0,

    /// <summary>Existing key, read.</summary>
    Loaded,

    /// <summary>Key absent, created.</summary>
    Created,

    /// <summary>Key unreadable, replaced (policy <see cref="CorruptKeyPolicy.Regenerate"/>).</summary>
    Regenerated,

    /// <summary>Key unreadable, left in place and unavailable (policy <see cref="CorruptKeyPolicy.Fail"/>).</summary>
    Corrupt,
}

/// <summary>
/// Result of the loading of a key. <see cref="ToString"/> never reveals the key.
/// </summary>
public sealed class KeyLoadResult
{
    private readonly byte[]? _key;

    internal KeyLoadResult(KeyLoadStatus status, byte[]? key)
    {
        Status = status;
        _key = key;
    }

    /// <summary>Gets the outcome of the loading.</summary>
    public KeyLoadStatus Status { get; }

    /// <summary>Gets the key (null if unavailable). Never log it.</summary>
    /// <remarks>Explicit conversion: a null <c>byte[]</c> implicitly converted would give a NON-null empty
    /// memory (implicit operator of <see cref="ReadOnlyMemory{T}"/> applied to the null literal).</remarks>
    public ReadOnlyMemory<byte>? Key => _key is null ? (ReadOnlyMemory<byte>?)null : new ReadOnlyMemory<byte>(_key);

    /// <summary>Gets a value indicating whether the key is usable.</summary>
    public bool IsAvailable => _key is not null;

    /// <inheritdoc />
    public override string ToString() => "KeyLoadResult(" + Status.ToString() + ")";
}

/// <summary>
/// Store of the plugin's secrets, outside the configuration (audit F6, ADR-004 §3, ADR-006 §2):
/// <c>DataPath/odysee/keys/&lt;name&gt;.key</c> files with 0600 in a 0700 folder.
/// </summary>
public interface IPluginKeyStore
{
    /// <summary>
    /// Loads a 32-byte key, or creates it if absent. The result is kept in memory for the lifetime of the
    /// process.
    /// </summary>
    /// <param name="name">Key name (<c>[a-z0-9-]{1,32}</c>).</param>
    /// <param name="corruptPolicy">Course of action if the file exists but is unreadable.</param>
    /// <returns>The result.</returns>
    KeyLoadResult GetOrCreateKey(string name, CorruptKeyPolicy corruptPolicy);

    /// <summary>
    /// Replaces a key with a fresh key (explicit administrator action, ADR-002 §1 a). The old file, if it
    /// exists, is kept under another name (<c>&lt;name&gt;.key.replaced-YYYYMMDDhhmmss</c>, permissions unchanged) to
    /// allow restoring it by hand; the new key is written atomically with 0600.
    /// </summary>
    /// <param name="name">Key name.</param>
    /// <returns>The result (fresh key), or an unavailable key if the write fails.</returns>
    KeyLoadResult ReplaceKey(string name);

    /// <summary>
    /// Indicates whether the file of a key exists, without reading or creating it (identity key checks, ADR-002 §1 a).
    /// </summary>
    /// <param name="name">Key name.</param>
    /// <returns>True if the file exists.</returns>
    bool KeyFileExists(string name);

    /// <summary>
    /// Gives the current generation of a user's secrets (0 by default). Planned for phase 5: incrementing
    /// the generation revokes everything derived or encrypted with the previous generation (audit M6).
    /// </summary>
    /// <param name="userId">Jellyfin user.</param>
    /// <returns>The generation.</returns>
    int GetUserGeneration(Guid userId);

    /// <summary>
    /// Increments and persists the generation of a user's secrets.
    /// </summary>
    /// <param name="userId">Jellyfin user.</param>
    /// <returns>The new generation.</returns>
    int AdvanceUserGeneration(Guid userId);
}

/// <summary>
/// On-disk implementation of <see cref="IPluginKeyStore"/>.
/// </summary>
/// <remarks>
/// Synchronous input-output accepted: each key is read only once (32 bytes), at startup or at first
/// use, then kept in memory. Atomic write: temporary file created with 0600 (<c>UnixCreateMode</c>, never a
/// <c>chmod</c> afterwards), flushed to disk, then renamed.
/// </remarks>
public sealed partial class PluginKeyStore : IPluginKeyStore
{
    /// <summary>Size of the keys, in bytes.</summary>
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
    /// <param name="applicationPaths">Server paths (<c>DataPath</c>).</param>
    /// <param name="logger">Logger.</param>
    public PluginKeyStore(IApplicationPaths applicationPaths, ILogger<PluginKeyStore> logger)
        : this(Path.Combine((applicationPaths ?? throw new ArgumentNullException(nameof(applicationPaths))).DataPath, "odysee"), logger)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginKeyStore"/> class (tests).
    /// </summary>
    /// <param name="pluginDirectory">Plugin data folder (<c>DataPath/odysee</c>).</param>
    /// <param name="logger">Logger.</param>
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
            throw new ArgumentException("Invalid key name.", nameof(name));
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
            throw new ArgumentException("Invalid key name.", nameof(name));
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
                _logger.LogWarning("Key {KeyName} replaced at the administrator's request; the old file is kept.", name);
                return result;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogError("Key {KeyName} not replaced ({ErrorType}).", name, ex.GetType().Name);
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
            throw new ArgumentException("Invalid key name.", nameof(name));
        }

        try
        {
            return File.Exists(Path.Combine(_keysDirectory, name + ".key"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true; // unreadable: out of caution, never conclude it is absent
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
                        "Key {KeyName} unreadable: file kept as is, no regeneration. Administrator intervention required (plugin keys folder).",
                        name);
                    return new KeyLoadResult(KeyLoadStatus.Corrupt, null);
                }

                var regenerated = RandomNumberGenerator.GetBytes(KeySize);
                WriteAtomically(path, regenerated, overwrite: true);
                _logger.LogWarning("Key {KeyName} unreadable: regenerated.", name);
                return new KeyLoadResult(KeyLoadStatus.Regenerated, regenerated);
            }

            var created = RandomNumberGenerator.GetBytes(KeySize);
            if (!WriteAtomically(path, created, overwrite: false))
            {
                // Created in the meantime by another caller: read again instead of overwriting.
                var raced = File.ReadAllBytes(path);
                return raced.Length == KeySize
                    ? new KeyLoadResult(KeyLoadStatus.Loaded, raced)
                    : new KeyLoadResult(KeyLoadStatus.Corrupt, null);
            }

            _logger.LogInformation("Key {KeyName} created.", name);
            return new KeyLoadResult(KeyLoadStatus.Created, created);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError("Key {KeyName} unavailable ({ErrorType}).", name, ex.GetType().Name);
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
            // No silent reset: it would resurrect revoked secrets.
            throw new InvalidOperationException("Secret generations file unreadable.", ex);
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

            // Mode set at creation (no window with wide permissions), then tightened if the folder already existed.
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

    /// <summary>Writes a file atomically. False if <paramref name="overwrite"/> is false and the target exists.</summary>
    private static bool WriteAtomically(string path, byte[] content, bool overwrite)
        => AtomicFile.Write(path, content, overwrite);

    [GeneratedRegex(@"^[a-z0-9-]{1,32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyNameRegex();
}
