using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Odysee.Security;

/// <summary>
/// Écriture atomique de fichiers privés du plugin (ADR-004 §3, RS-M7) : fichier temporaire du même dossier créé en 0600
/// dès la création (<c>UnixCreateMode</c>, jamais de <c>chmod</c> après coup), vidé sur disque, puis renommé.
/// </summary>
public static class AtomicFile
{
    private const UnixFileMode FileMode600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode DirectoryMode700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// Crée un dossier en 0700 (resserré s'il existait avec des droits plus larges).
    /// </summary>
    /// <param name="directory">Dossier.</param>
    public static void EnsurePrivateDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
            return;
        }

        Directory.CreateDirectory(directory, DirectoryMode700);
        if ((File.GetUnixFileMode(directory) & ~DirectoryMode700) != 0)
        {
            File.SetUnixFileMode(directory, DirectoryMode700);
        }
    }

    /// <summary>
    /// Écrit un fichier de façon atomique.
    /// </summary>
    /// <param name="path">Chemin final.</param>
    /// <param name="content">Contenu.</param>
    /// <param name="overwrite">Remplacer une cible existante.</param>
    /// <returns>Faux si <paramref name="overwrite"/> est faux et que la cible existe.</returns>
    public static bool Write(string path, byte[] content, bool overwrite)
    {
        var temp = TemporaryPathOf(path);
        try
        {
            using (var stream = new FileStream(temp, Options()))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            return Commit(temp, path, overwrite);
        }
        finally
        {
            DeleteQuietly(temp);
        }
    }

    /// <summary>
    /// Écrit un fichier de façon atomique et asynchrone (toujours en remplaçant la cible).
    /// </summary>
    /// <param name="path">Chemin final.</param>
    /// <param name="content">Contenu.</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Une tâche.</returns>
    public static async Task WriteAsync(string path, byte[] content, CancellationToken cancellationToken)
    {
        var temp = TemporaryPathOf(path);
        try
        {
            var options = Options();
            options.Options = FileOptions.Asynchronous;
            var stream = new FileStream(temp, options);
            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
#pragma warning disable CA1849 // Pas d'équivalent asynchrone de Flush(flushToDisk: true) (fsync).
                stream.Flush(flushToDisk: true);
#pragma warning restore CA1849
            }

            Commit(temp, path, overwrite: true);
        }
        finally
        {
            DeleteQuietly(temp);
        }
    }

    private static string TemporaryPathOf(string path)
        => Path.Combine(Path.GetDirectoryName(path)!, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + ".tmp");

    private static FileStreamOptions Options()
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = FileMode600;
        }

        return options;
    }

    private static bool Commit(string temp, string path, bool overwrite)
    {
        try
        {
            File.Move(temp, path, overwrite);
            return true;
        }
        catch (IOException) when (!overwrite && File.Exists(path))
        {
            return false;
        }
    }

    private static void DeleteQuietly(string temp)
    {
        if (File.Exists(temp))
        {
            File.Delete(temp);
        }
    }
}
