using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Odysee.Security;

/// <summary>
/// Atomic writing of private plugin files (ADR-004 §3, RS-M7): temporary file in the same folder created with 0600
/// from creation (<c>UnixCreateMode</c>, never a <c>chmod</c> afterwards), flushed to disk, then renamed.
/// </summary>
public static class AtomicFile
{
    private const UnixFileMode FileMode600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode DirectoryMode700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// Creates a folder with 0700 (tightened if it existed with wider permissions).
    /// </summary>
    /// <param name="directory">Folder.</param>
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
    /// Writes a file atomically.
    /// </summary>
    /// <param name="path">Final path.</param>
    /// <param name="content">Content.</param>
    /// <param name="overwrite">Replace an existing target.</param>
    /// <returns>False if <paramref name="overwrite"/> is false and the target exists.</returns>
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
    /// Writes a file atomically and asynchronously (always replacing the target).
    /// </summary>
    /// <param name="path">Final path.</param>
    /// <param name="content">Content.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task.</returns>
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
#pragma warning disable CA1849 // No asynchronous equivalent of Flush(flushToDisk: true) (fsync).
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
