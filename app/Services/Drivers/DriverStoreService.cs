using System.Diagnostics;
using System.Text;
using Rapr;
using Rapr.Utils;

namespace DeepSeekCHAN.Services.Drivers;

public enum DriverBackend
{
    Native,
    Dism,
    PnpUtil,
}

public sealed record DriverStoreSnapshot(
    IReadOnlyList<DriverStoreEntry> Entries,
    bool DevicesKnown,
    DriverBackend Backend,
    bool Offline);

public sealed class DriverStoreService
{
    private static readonly object LogLock = new();
    private IDriverStore? _store;

    public DriverBackend Backend { get; private set; } = DriverBackend.Native;

    public bool Offline => this._store?.Type == DriverStoreType.Offline;

    public string? OfflinePath { get; private set; }

    public bool SupportsAddInstall => this._store?.SupportAddInstall == true;

    public bool SupportsForceDeletion => this._store?.SupportForceDeletion == true;

    public bool SupportsDeviceName => this._store?.SupportDeviceNameColumn == true;

    public bool SupportsExportDriver => this._store?.SupportExportDriver == true;

    public bool SupportsExportAll => this._store?.SupportExportAllDrivers == true;

    public static bool NativeAvailable => OperatingSystem.IsWindowsVersionAtLeast(6, 2);

    public static bool DismAvailable => DismUtil.IsDismAvailable;

    public static bool PnpUtilAvailable => OperatingSystem.IsWindows() && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    public static string LogPath
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeepSeekCHAN", "Logs");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "drivers.log");
        }
    }

    public void Configure(DriverBackend backend, string? offlinePath)
    {
        if (backend == DriverBackend.PnpUtil && !string.IsNullOrWhiteSpace(offlinePath))
        {
            throw new InvalidOperationException("PnpUtil only supports the online driver store.");
        }

        this.Backend = backend;
        this.OfflinePath = string.IsNullOrWhiteSpace(offlinePath) ? null : offlinePath;
        this._store = backend switch
        {
            DriverBackend.Native => this.OfflinePath is null ? new NativeDriverStore() : new NativeDriverStore(this.OfflinePath),
            DriverBackend.Dism => this.OfflinePath is null ? new DismUtil() : new DismUtil(this.OfflinePath),
            DriverBackend.PnpUtil => new PnpUtil(),
            _ => new NativeDriverStore(),
        };
        Log($"Configured backend={backend}, offline={this.OfflinePath ?? "online"}.");
    }

    public Task<DriverStoreSnapshot> EnumerateAsync(CancellationToken cancellationToken = default)
    {
        var store = this._store ?? throw new InvalidOperationException("Driver store is not configured.");
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entries = store.EnumeratePackages() ?? new List<DriverStoreEntry>();
            Log($"Enumerated {entries.Count} driver package(s), type={store.Type}.");
            return new DriverStoreSnapshot(entries, store.SupportDeviceNameColumn, this.Backend, store.Type == DriverStoreType.Offline);
        }, cancellationToken);
    }

    public Task<(bool Success, int Failed, string Message)> DeleteAsync(
        IReadOnlyList<DriverStoreEntry> entries,
        bool force,
        CancellationToken cancellationToken = default)
    {
        var store = this._store ?? throw new InvalidOperationException("Driver store is not configured.");
        return Task.Run(() =>
        {
            var failed = 0;
            var messages = new StringBuilder();
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    Log($"Delete {entry.DriverInfName} ({entry.DriverPublishedName}), force={force}.");
                    if (!store.DeleteDriver(entry, force))
                    {
                        failed++;
                        messages.AppendLine($"{entry.DriverInfName}: {entry.DriverPublishedName}");
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    messages.AppendLine($"{entry.DriverInfName}: {ex.Message}");
                    Log("Delete failed: " + ex);
                }
            }

            return (failed == 0, failed, messages.ToString().Trim());
        }, cancellationToken);
    }

    public Task<(bool Success, int Added, string Message)> AddAsync(
        string folder,
        bool install,
        CancellationToken cancellationToken = default)
    {
        var store = this._store ?? throw new InvalidOperationException("Driver store is not configured.");
        return Task.Run(() =>
        {
            var infFiles = Directory.GetFiles(folder, "*.inf", SearchOption.TopDirectoryOnly);
            if (infFiles.Length == 0)
            {
                infFiles = Directory.GetFiles(folder, "*.inf", SearchOption.AllDirectories);
            }

            if (infFiles.Length == 0)
            {
                return (false, 0, "No INF file was found in the selected folder.");
            }

            var added = 0;
            var messages = new StringBuilder();
            foreach (var inf in infFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    Log($"Add {inf}, install={install}.");
                    if (store.AddDriver(inf, install))
                    {
                        added++;
                    }
                    else
                    {
                        messages.AppendLine(Path.GetFileName(inf));
                    }
                }
                catch (Exception ex)
                {
                    messages.AppendLine($"{Path.GetFileName(inf)}: {ex.Message}");
                    Log("Add failed: " + ex);
                }
            }

            return (messages.Length == 0, added, messages.ToString().Trim());
        }, cancellationToken);
    }

    public Task<(bool Success, string Message)> ExportAsync(
        IReadOnlyList<DriverStoreEntry> entries,
        string destination,
        CancellationToken cancellationToken = default)
    {
        var store = this._store ?? throw new InvalidOperationException("Driver store is not configured.");
        return Task.Run(() =>
        {
            var failed = new List<string>();
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    Log($"Export {entry.DriverInfName} to {destination}.");
                    if (!store.ExportDriver(entry, destination))
                    {
                        failed.Add(entry.DriverInfName);
                    }
                }
                catch (Exception ex)
                {
                    failed.Add($"{entry.DriverInfName}: {ex.Message}");
                    Log("Export failed: " + ex);
                }
            }

            return (failed.Count == 0, string.Join(Environment.NewLine, failed));
        }, cancellationToken);
    }

    public Task<(bool Success, string Message)> ExportAllAsync(
        string destination,
        CancellationToken cancellationToken = default)
    {
        var store = this._store ?? throw new InvalidOperationException("Driver store is not configured.");
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                Log($"Export all to {destination}.");
                return (store.ExportAllDrivers(destination), string.Empty);
            }
            catch (Exception ex)
            {
                Log("Export all failed: " + ex);
                return (false, ex.Message);
            }
        }, cancellationToken);
    }

    public static Task<IReadOnlyList<GhostDevice>> GetGhostDevicesAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<GhostDevice>>(() => ConfigManager.GetGhostDevices(), cancellationToken);
    }

    public static Task<int> RemoveGhostDevicesAsync(IEnumerable<GhostDevice> devices, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var failed = 0;
            foreach (var device in devices)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    Log($"Remove ghost device {device.InstanceId}.");
                    if (!ConfigManager.TryRemoveGhostDevice(device.InstanceId))
                    {
                        failed++;
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    Log("Remove ghost failed: " + ex);
                }
            }

            return failed;
        }, cancellationToken);
    }

    public static void Log(string message)
    {
        try
        {
            lock (LogLock)
            {
                File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never break driver operations.
        }
    }
}
