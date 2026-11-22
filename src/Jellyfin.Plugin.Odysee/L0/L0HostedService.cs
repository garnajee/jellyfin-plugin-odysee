// L0 EXPERIMENT (phase 3) — throwaway code. L0.7 (AddHostedService) + L0.8 (Data Protection) + L0.6 event wiring.
#pragma warning disable CS1591, SA1600, CA1812, CA1848, CA2254, CA1031
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.L0;

public sealed class L0HostedService : IHostedService
{
    private readonly IApplicationPaths _paths;
    private readonly IUserDataManager _userData;
    private readonly ILibraryManager _libraryManager;
    private readonly L0RetentionService _retention;
    private readonly L0Runtime _runtime;
    private readonly ILogger<L0HostedService> _logger;

    public L0HostedService(IApplicationPaths paths, IUserDataManager userData, ILibraryManager libraryManager, L0RetentionService retention, L0Runtime runtime, ILogger<L0HostedService> logger)
    {
        _paths = paths;
        _userData = userData;
        _libraryManager = libraryManager;
        _retention = retention;
        _runtime = runtime;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("L0-HOSTED StartAsync called (AddHostedService from IPluginServiceRegistrator works); marker prefix={Prefix}...", _runtime.Marker[..4]);
        _userData.UserDataSaved += _retention.OnUserDataSaved;
        _libraryManager.ItemRemoved += _retention.OnItemRemoved;
        ProbeDataProtection();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _userData.UserDataSaved -= _retention.OnUserDataSaved;
        _libraryManager.ItemRemoved -= _retention.OnItemRemoved;
        _logger.LogInformation("L0-HOSTED StopAsync called");
        return Task.CompletedTask;
    }

    private void ProbeDataProtection()
    {
        try
        {
            var keyDir = new DirectoryInfo(Path.Combine(_paths.DataPath, "odysee-l0", "keys"));
            var provider = DataProtectionProvider.Create(keyDir, b => b.SetApplicationName("Jellyfin.Plugin.Odysee"));
            var userA = Guid.NewGuid().ToString("N");
            var protector = provider.CreateProtector("odysee.user-secrets.v1." + userA);
            var cipher = protector.Protect("l0-probe-not-a-secret");
            var plain = protector.Unprotect(cipher);
            string crossUser;
            try
            {
                provider.CreateProtector("odysee.user-secrets.v1." + Guid.NewGuid().ToString("N")).Unprotect(cipher);
                crossUser = "DECRYPTED (bad)";
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                crossUser = "refused (good)";
            }

            var files = keyDir.Exists
                ? string.Join(", ", keyDir.GetFiles().Select(f => f.Name + " mode=" + Convert.ToString((int)File.GetUnixFileMode(f.FullName), 8)
                    + " encrypted=" + File.ReadAllText(f.FullName).Contains("encryptedSecret", StringComparison.Ordinal)))
                : "(none)";
            var dirMode = keyDir.Exists ? Convert.ToString((int)File.GetUnixFileMode(keyDir.FullName), 8) : "-";
            _logger.LogInformation(
                "L0-DP DataProtectionProvider.Create OK: roundtrip={Ok} crossUserPurpose={Cross} keyDir={Dir} dirMode={DirMode} files=[{Files}] runtime={Runtime}",
                plain == "l0-probe-not-a-secret",
                crossUser,
                keyDir.FullName,
                dirMode,
                files,
                typeof(DataProtectionProvider).Assembly.GetName().Version);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "L0-DP DataProtectionProvider.Create FAILED");
        }
    }
}
