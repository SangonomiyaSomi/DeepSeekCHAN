using System.Runtime.InteropServices;

namespace DeepSeekCHAN.Services.Dism;

internal enum DismLogLevel
{
    Errors = 0,
    ErrorsWarnings = 1,
    ErrorsWarningsInfo = 2,
}

internal enum DismPackageFeatureState
{
    NotPresent = 0,
    UninstallPending = 1,
    Staged = 2,
    Removed = 3,
    Installed = 4,
    InstallPending = 5,
    Superseded = 6,
    PartiallyInstalled = 7,
}

internal enum DismRestartType
{
    No = 0,
    Possible = 1,
    Required = 2,
}

internal enum DismPackageIdentifier
{
    None = 0,
    Name = 1,
    Path = 2,
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct DismFeature
{
    public IntPtr FeatureName;
    public DismPackageFeatureState State;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct DismFeatureInfo
{
    public IntPtr FeatureName;
    public DismPackageFeatureState FeatureState;
    public IntPtr DisplayName;
    public IntPtr Description;
    public DismRestartType RestartRequired;
    public IntPtr CustomProperty;
    public uint CustomPropertyCount;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct DismCapability
{
    public IntPtr Name;
    public DismPackageFeatureState State;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct DismCapabilityInfo
{
    public IntPtr Name;
    public DismPackageFeatureState State;
    public IntPtr DisplayName;
    public IntPtr Description;
    public uint DownloadSize;
    public uint InstallSize;
}

internal sealed class DismException(string message, int hresult) : Exception($"{message} (0x{hresult & 0xFFFFFFFF:X8})")
{
}

/// <summary>Thin, packed-struct wrapper around DismApi.dll. The API header uses #pragma pack(push, 1).</summary>
internal sealed class DismApiClient : IDisposable
{
    public const string OnlineImage = "DISM_{53BFAE52-B167-4E2F-A258-0A37B57FF845}";

    private const string Dll = "DismApi.dll";

    internal static readonly object Gate = new();

    [DllImport(Dll)]
    private static extern int DismInitialize(DismLogLevel logLevel, string? logFilePath, string? scratchDirectory);

    [DllImport(Dll, CharSet = CharSet.Unicode)]
    private static extern int DismOpenSession(string? imagePath, string? windowsDirectory, string? systemDrive, out uint session);

    [DllImport(Dll)]
    private static extern int DismCloseSession(uint session);

    [DllImport(Dll)]
    private static extern int DismShutdown();

    [DllImport(Dll)]
    private static extern void DismDelete(IntPtr pointer);

    [DllImport(Dll, CharSet = CharSet.Unicode)]
    private static extern int DismGetFeatures(uint session, string? identifier, DismPackageIdentifier packageIdentifier, out IntPtr features, out uint count);

    [DllImport(Dll, CharSet = CharSet.Unicode)]
    private static extern int DismGetFeatureInfo(uint session, string featureName, string? identifier, DismPackageIdentifier packageIdentifier, out IntPtr info);

    [DllImport(Dll, CharSet = CharSet.Unicode)]
    private static extern int DismGetFeatureParent(uint session, string featureName, string? identifier, DismPackageIdentifier packageIdentifier, out IntPtr features, out uint count);

    [DllImport(Dll, CharSet = CharSet.Unicode)]
    private static extern int DismGetCapabilities(uint session, out IntPtr capabilities, out uint count);

    [DllImport(Dll, CharSet = CharSet.Unicode)]
    private static extern int DismGetCapabilityInfo(uint session, string name, out IntPtr info);

    private uint _session;
    private bool _initialized;

    public void Open()
    {
        var hr = DismInitialize(DismLogLevel.Errors, null, null);
        if (hr < 0) throw new DismException("DismInitialize", hr);
        _initialized = true;

        hr = DismOpenSession(OnlineImage, null, null, out _session);
        if (hr < 0) throw new DismException("DismOpenSession", hr);
    }

    public IReadOnlyList<(string Name, DismPackageFeatureState State)> GetFeatures()
    {
        EnsureOpen();
        var hr = DismGetFeatures(_session, null, DismPackageIdentifier.None, out var pointer, out var count);
        if (hr < 0) throw new DismException("DismGetFeatures", hr);
        try
        {
            var list = new List<(string, DismPackageFeatureState)>((int)count);
            var size = Marshal.SizeOf<DismFeature>();
            for (var i = 0; i < count; i++)
            {
                var feature = Marshal.PtrToStructure<DismFeature>(IntPtr.Add(pointer, i * size));
                var name = Marshal.PtrToStringUni(feature.FeatureName);
                if (!string.IsNullOrEmpty(name)) list.Add((name, feature.State));
            }
            return list;
        }
        finally
        {
            if (pointer != IntPtr.Zero) DismDelete(pointer);
        }
    }

    public (string? DisplayName, string? Description, DismPackageFeatureState State, DismRestartType Restart) GetFeatureInfo(string featureName)
    {
        EnsureOpen();
        var hr = DismGetFeatureInfo(_session, featureName, null, DismPackageIdentifier.None, out var pointer);
        if (hr < 0) throw new DismException("DismGetFeatureInfo", hr);
        try
        {
            var info = Marshal.PtrToStructure<DismFeatureInfo>(pointer);
            return (Marshal.PtrToStringUni(info.DisplayName), Marshal.PtrToStringUni(info.Description), info.FeatureState, info.RestartRequired);
        }
        finally
        {
            DismDelete(pointer);
        }
    }

    public IReadOnlyList<string> GetFeatureParents(string featureName)
    {
        EnsureOpen();
        var hr = DismGetFeatureParent(_session, featureName, null, DismPackageIdentifier.None, out var pointer, out var count);
        if (hr < 0) throw new DismException("DismGetFeatureParent", hr);
        try
        {
            var list = new List<string>((int)count);
            var size = Marshal.SizeOf<DismFeature>();
            for (var i = 0; i < count; i++)
            {
                var feature = Marshal.PtrToStructure<DismFeature>(IntPtr.Add(pointer, i * size));
                var name = Marshal.PtrToStringUni(feature.FeatureName);
                if (!string.IsNullOrEmpty(name)) list.Add(name);
            }
            return list;
        }
        finally
        {
            if (pointer != IntPtr.Zero) DismDelete(pointer);
        }
    }

    public IReadOnlyList<(string Name, DismPackageFeatureState State)> GetCapabilities()
    {
        EnsureOpen();
        var hr = DismGetCapabilities(_session, out var pointer, out var count);
        if (hr < 0) throw new DismException("DismGetCapabilities", hr);
        try
        {
            var list = new List<(string, DismPackageFeatureState)>((int)count);
            var size = Marshal.SizeOf<DismCapability>();
            for (var i = 0; i < count; i++)
            {
                var capability = Marshal.PtrToStructure<DismCapability>(IntPtr.Add(pointer, i * size));
                var name = Marshal.PtrToStringUni(capability.Name);
                if (!string.IsNullOrEmpty(name)) list.Add((name, capability.State));
            }
            return list;
        }
        finally
        {
            if (pointer != IntPtr.Zero) DismDelete(pointer);
        }
    }

    public (string? DisplayName, string? Description, DismPackageFeatureState State, uint DownloadSize, uint InstallSize) GetCapabilityInfo(string name)
    {
        EnsureOpen();
        var hr = DismGetCapabilityInfo(_session, name, out var pointer);
        if (hr < 0) throw new DismException("DismGetCapabilityInfo", hr);
        try
        {
            var info = Marshal.PtrToStructure<DismCapabilityInfo>(pointer);
            return (Marshal.PtrToStringUni(info.DisplayName), Marshal.PtrToStringUni(info.Description), info.State, info.DownloadSize, info.InstallSize);
        }
        finally
        {
            DismDelete(pointer);
        }
    }

    private void EnsureOpen()
    {
        if (!_initialized || _session == 0) throw new InvalidOperationException("DISM session is not open.");
    }

    public void Dispose()
    {
        if (_session != 0)
        {
            try { DismCloseSession(_session); } catch { }
            _session = 0;
        }
        if (_initialized)
        {
            try { DismShutdown(); } catch { }
            _initialized = false;
        }
    }
}
