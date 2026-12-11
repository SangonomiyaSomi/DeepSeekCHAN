using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace DeepSeekCHAN.Services.Power;

internal enum PowerDataAccessor
{
    AcSettingIndex = 0,
    DcSettingIndex = 1,
    FriendlyName = 2,
    Description = 3,
    PossibleSetting = 4,
    PossibleSettingFriendlyName = 5,
    PossibleSettingDescription = 6,
    DefaultAc = 7,
    DefaultDc = 8,
    ValueMin = 9,
    ValueMax = 10,
    ValueIncrement = 11,
    ValueUnits = 12,
    IconResource = 13,
    DefaultSecurityDescriptor = 14,
    Attributes = 15,
    Scheme = 16,
    Subgroup = 17,
    IndividualSetting = 18,
    ActiveScheme = 19,
    CreateScheme = 20,
    AcMax = 21,
    DcMax = 22,
    AcMin = 23,
    DcMin = 24,
    Profile = 25,
    OverlayScheme = 26,
    ActiveOverlayScheme = 27,
}

internal enum PowerPlatformRole
{
    Unspecified = 0,
    Desktop = 1,
    Mobile = 2,
    Workstation = 3,
    EnterpriseServer = 4,
    SohoServer = 5,
    AppliancePc = 6,
    PerformanceServer = 7,
    Slate = 8,
}

internal static class PowerNative
{
    public const uint ErrorSuccess = 0;
    public const uint ErrorMoreData = 234;
    public const uint KeyRead = 0x20019;
    public static readonly Guid NoSubgroupGuid = new("fea3413e-7e05-4911-9a71-700331f1c294");

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerGetActiveScheme(IntPtr rootPowerKey, ref IntPtr schemeGuid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("powrprof.dll", SetLastError = true)]
    public static extern uint PowerSetActiveScheme(IntPtr rootPowerKey, ref Guid schemeGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerEnumerate(IntPtr rootPowerKey, IntPtr schemeGuid, IntPtr subGroupGuid, PowerDataAccessor access, int index, ref Guid buffer, ref int bufferSize);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerEnumerate(IntPtr rootPowerKey, ref Guid schemeGuid, IntPtr subGroupGuid, PowerDataAccessor access, int index, ref Guid buffer, ref int bufferSize);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerEnumerate(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, PowerDataAccessor access, int index, ref Guid buffer, ref int bufferSize);

    [DllImport("powrprof.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint PowerReadFriendlyName(IntPtr rootPowerKey, ref Guid schemeGuid, IntPtr subGroupGuid, IntPtr settingGuid, StringBuilder buffer, ref int bufferSize);

    [DllImport("powrprof.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint PowerReadFriendlyName(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, IntPtr settingGuid, StringBuilder buffer, ref int bufferSize);

    [DllImport("powrprof.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint PowerReadFriendlyName(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, StringBuilder buffer, ref int bufferSize);

    [DllImport("powrprof.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint PowerReadDescription(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, StringBuilder buffer, ref int bufferSize);

    [DllImport("powrprof.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint PowerReadDescription(IntPtr rootPowerKey, ref Guid schemeGuid, IntPtr subGroupGuid, IntPtr settingGuid, StringBuilder buffer, ref int bufferSize);

    [DllImport("powrprof.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint PowerReadPossibleFriendlyName(IntPtr rootPowerKey, ref Guid subGroupGuid, ref Guid settingGuid, int index, StringBuilder buffer, ref int bufferSize);

    [DllImport("powrprof.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint PowerReadPossibleDescription(IntPtr rootPowerKey, ref Guid subGroupGuid, ref Guid settingGuid, int index, StringBuilder buffer, ref int bufferSize);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerReadPossibleValue(IntPtr rootPowerKey, ref Guid subGroupGuid, ref Guid settingGuid, ref uint type, int index, IntPtr buffer, ref int bufferSize);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerReadValueMin(IntPtr rootPowerKey, ref Guid subGroupGuid, ref Guid settingGuid, ref uint valueMin);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerReadValueMax(IntPtr rootPowerKey, ref Guid subGroupGuid, ref Guid settingGuid, ref uint valueMax);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerReadValueIncrement(IntPtr rootPowerKey, ref Guid subGroupGuid, ref Guid settingGuid, ref uint valueIncrement);

    [DllImport("powrprof.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint PowerReadValueUnitsSpecifier(IntPtr rootPowerKey, ref Guid subGroupGuid, ref Guid settingGuid, StringBuilder units, ref int bufferSize);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerReadSettingAttributes(ref Guid subGroupGuid, ref Guid settingGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerReadSettingAttributes(ref Guid subGroupGuid, IntPtr settingGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerWriteSettingAttributes(ref Guid subGroupGuid, ref Guid settingGuid, uint attributes);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerWriteSettingAttributes(ref Guid subGroupGuid, IntPtr settingGuid, uint attributes);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, ref uint value);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerReadDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, ref uint value);

    [DllImport("powrprof.dll", SetLastError = true)]
    public static extern uint PowerWriteACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, uint value);

    [DllImport("powrprof.dll", SetLastError = true)]
    public static extern uint PowerWriteDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, uint value);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern PowerPlatformRole PowerDeterminePlatformRole();

    [DllImport("powrprof.dll", SetLastError = true)]
    public static extern uint PowerGetActualOverlayScheme(ref Guid overlayGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    public static extern uint PowerSetActiveOverlayScheme(ref Guid overlayGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    public static extern uint PowerGetEffectiveOverlayScheme(ref Guid overlayGuid);

    public static Guid GetActiveScheme()
    {
        IntPtr ptr = IntPtr.Zero;
        uint rc = PowerGetActiveScheme(IntPtr.Zero, ref ptr);
        if (rc != 0 || ptr == IntPtr.Zero) return Guid.Empty;
        try { return Marshal.PtrToStructure<Guid>(ptr); }
        finally { LocalFree(ptr); }
    }

    public static bool SetActiveScheme(Guid scheme)
    {
        if (scheme == Guid.Empty) return false;
        return PowerSetActiveScheme(IntPtr.Zero, ref scheme) == 0;
    }

    public static IEnumerable<Guid> EnumerateGuids(PowerDataAccessor access)
    {
        Guid buffer = Guid.Empty;
        int size = Marshal.SizeOf<Guid>();
        for (int i = 0; i < 4096; i++)
        {
            uint rc = PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, access, i, ref buffer, ref size);
            if (rc != 0) yield break;
            yield return buffer;
            size = Marshal.SizeOf<Guid>();
        }
    }

    public static IEnumerable<Guid> EnumerateSubgroups(Guid scheme)
    {
        Guid buffer = Guid.Empty;
        int size = Marshal.SizeOf<Guid>();
        for (int i = 0; i < 4096; i++)
        {
            uint rc = PowerEnumerate(IntPtr.Zero, ref scheme, IntPtr.Zero, PowerDataAccessor.Subgroup, i, ref buffer, ref size);
            if (rc != 0) yield break;
            yield return buffer;
            size = Marshal.SizeOf<Guid>();
        }
    }

    public static IEnumerable<Guid> EnumerateSettings(Guid scheme, Guid subgroup)
    {
        Guid buffer = Guid.Empty;
        int size = Marshal.SizeOf<Guid>();
        for (int i = 0; i < 16384; i++)
        {
            uint rc = PowerEnumerate(IntPtr.Zero, ref scheme, ref subgroup, PowerDataAccessor.IndividualSetting, i, ref buffer, ref size);
            if (rc != 0) yield break;
            yield return buffer;
            size = Marshal.SizeOf<Guid>();
        }
    }

    public static string ReadSchemeName(Guid scheme)
    {
        var sb = new StringBuilder(512);
        int size = sb.Capacity;
        uint rc = PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, sb, ref size);
        if (rc == ErrorMoreData) { sb.Capacity = size; rc = PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, sb, ref size); }
        return rc == 0 ? sb.ToString() : scheme.ToString();
    }

    public static string ReadSchemeDescription(Guid scheme)
    {
        var sb = new StringBuilder(512);
        int size = sb.Capacity;
        uint rc = PowerReadDescription(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, sb, ref size);
        if (rc == ErrorMoreData) { sb.Capacity = size; rc = PowerReadDescription(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, sb, ref size); }
        return rc == 0 ? sb.ToString() : "";
    }

    public static string ReadSubgroupName(Guid scheme, Guid subgroup)
    {
        if (subgroup == NoSubgroupGuid) return "System";
        var sb = new StringBuilder(512);
        int size = sb.Capacity;
        uint rc = PowerReadFriendlyName(IntPtr.Zero, ref scheme, ref subgroup, IntPtr.Zero, sb, ref size);
        if (rc == ErrorMoreData) { sb.Capacity = size; rc = PowerReadFriendlyName(IntPtr.Zero, ref scheme, ref subgroup, IntPtr.Zero, sb, ref size); }
        return rc == 0 ? sb.ToString() : subgroup.ToString();
    }

    public static string ReadSettingName(Guid scheme, Guid subgroup, Guid setting)
    {
        var sb = new StringBuilder(512);
        int size = sb.Capacity;
        uint rc = PowerReadFriendlyName(IntPtr.Zero, ref scheme, ref subgroup, ref setting, sb, ref size);
        if (rc == ErrorMoreData) { sb.Capacity = size; rc = PowerReadFriendlyName(IntPtr.Zero, ref scheme, ref subgroup, ref setting, sb, ref size); }
        return rc == 0 ? sb.ToString() : setting.ToString();
    }

    public static string ReadSettingDescription(Guid scheme, Guid subgroup, Guid setting)
    {
        var sb = new StringBuilder(512);
        int size = sb.Capacity;
        uint rc = PowerReadDescription(IntPtr.Zero, ref scheme, ref subgroup, ref setting, sb, ref size);
        if (rc == ErrorMoreData) { sb.Capacity = size; rc = PowerReadDescription(IntPtr.Zero, ref scheme, ref subgroup, ref setting, sb, ref size); }
        return rc == 0 ? sb.ToString() : "";
    }

    public static string? ReadPossibleName(Guid subgroup, Guid setting, int index)
    {
        var sb = new StringBuilder(256);
        int size = sb.Capacity;
        uint rc = PowerReadPossibleFriendlyName(IntPtr.Zero, ref subgroup, ref setting, index, sb, ref size);
        if (rc == ErrorMoreData) { sb.Capacity = size; rc = PowerReadPossibleFriendlyName(IntPtr.Zero, ref subgroup, ref setting, index, sb, ref size); }
        return rc == 0 ? sb.ToString() : null;
    }

    public static string ReadPossibleDescription(Guid subgroup, Guid setting, int index)
    {
        var sb = new StringBuilder(256);
        int size = sb.Capacity;
        uint rc = PowerReadPossibleDescription(IntPtr.Zero, ref subgroup, ref setting, index, sb, ref size);
        if (rc == ErrorMoreData) { sb.Capacity = size; rc = PowerReadPossibleDescription(IntPtr.Zero, ref subgroup, ref setting, index, sb, ref size); }
        return rc == 0 ? sb.ToString() : "";
    }

    public static bool HasPossibleValue(Guid subgroup, Guid setting, int index)
    {
        uint type = 0;
        int size = 0;
        uint rc = PowerReadPossibleValue(IntPtr.Zero, ref subgroup, ref setting, ref type, index, IntPtr.Zero, ref size);
        return rc == 0 || rc == ErrorMoreData;
    }

    public static bool ReadRange(Guid subgroup, Guid setting, out uint min, out uint max, out uint increment)
    {
        min = 0; max = 0; increment = 0;
        uint rc1 = PowerReadValueMin(IntPtr.Zero, ref subgroup, ref setting, ref min);
        uint rc2 = PowerReadValueMax(IntPtr.Zero, ref subgroup, ref setting, ref max);
        uint rc3 = PowerReadValueIncrement(IntPtr.Zero, ref subgroup, ref setting, ref increment);
        return rc1 == 0 && rc2 == 0 && rc3 == 0;
    }

    public static string ReadUnits(Guid subgroup, Guid setting)
    {
        var sb = new StringBuilder(128);
        int size = sb.Capacity;
        uint rc = PowerReadValueUnitsSpecifier(IntPtr.Zero, ref subgroup, ref setting, sb, ref size);
        if (rc == ErrorMoreData) { sb.Capacity = size; rc = PowerReadValueUnitsSpecifier(IntPtr.Zero, ref subgroup, ref setting, sb, ref size); }
        return rc == 0 ? sb.ToString() : "";
    }

    public static bool ReadHidden(Guid subgroup, Guid setting) => (PowerReadSettingAttributes(ref subgroup, ref setting) & 1) != 0;

    public static bool SetHidden(Guid subgroup, Guid setting, bool hidden)
    {
        uint attrs = PowerReadSettingAttributes(ref subgroup, ref setting);
        if (hidden) attrs |= 1; else { attrs &= 0xFFFFFFFE; attrs |= 2; }
        if (PowerWriteSettingAttributes(ref subgroup, ref setting, attrs) != 0) return false;
        if (!hidden && subgroup != NoSubgroupGuid)
        {
            uint subAttrs = PowerReadSettingAttributes(ref subgroup, IntPtr.Zero);
            if ((subAttrs & 1) != 0)
            {
                subAttrs &= 0xFFFFFFFE;
                PowerWriteSettingAttributes(ref subgroup, IntPtr.Zero, subAttrs);
            }
        }
        return true;
    }

    public static uint ReadAcIndex(Guid scheme, Guid subgroup, Guid setting)
    {
        uint v = 0;
        return PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, ref v) == 0 ? v : 0;
    }

    public static uint ReadDcIndex(Guid scheme, Guid subgroup, Guid setting)
    {
        uint v = 0;
        return PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, ref v) == 0 ? v : 0;
    }

    public static bool WriteAcIndex(Guid scheme, Guid subgroup, Guid setting, uint value)
        => PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, value) == 0;

    public static bool WriteDcIndex(Guid scheme, Guid subgroup, Guid setting, uint value)
        => PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, value) == 0;

    public static bool IsMobile => PowerDeterminePlatformRole() == PowerPlatformRole.Mobile;

    public static bool AnyOverlays => EnumerateGuids(PowerDataAccessor.OverlayScheme).Any();

    public static Guid? GetActiveOverlay()
    {
        Guid g = Guid.Empty;
        return PowerGetActualOverlayScheme(ref g) == 0 && g != Guid.Empty ? g : null;
    }

    public static bool SetActiveOverlay(Guid overlay) => PowerSetActiveOverlayScheme(ref overlay) == 0;

    public static void ReapplyActive()
    {
        Guid active = GetActiveScheme();
        if (active != Guid.Empty) SetActiveScheme(active);
        Guid? overlay = GetActiveOverlay();
        if (overlay is Guid g) SetActiveOverlay(g);
    }
}