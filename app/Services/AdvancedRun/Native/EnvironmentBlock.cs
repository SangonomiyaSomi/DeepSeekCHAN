using System.Runtime.InteropServices;
using System.Text;

namespace DeepSeekCHAN.Services.AdvancedRun.Native;

internal sealed class EnvironmentBlock : IDisposable
{
    private readonly bool _fromUserEnv;
    private bool _disposed;

    private EnvironmentBlock(IntPtr pointer, bool fromUserEnv)
    {
        Pointer = pointer;
        _fromUserEnv = fromUserEnv;
    }

    public IntPtr Pointer { get; private set; }

    public static EnvironmentBlock Build(AdvancedRunOptions options, IntPtr token)
    {
        var compat = BuildCompatLayer(options);
        var mode = options.EnvironmentVariablesMode;

        if (mode == 1 && compat.Length == 0 && token != IntPtr.Zero)
        {
            if (NativeMethods.CreateEnvironmentBlock(out var tokenEnvironment, token, false))
            {
                return new EnvironmentBlock(tokenEnvironment, true);
            }
        }

        var values = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (mode != 3)
        {
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string key && entry.Value is string value) values[key] = value;
            }
        }

        if (mode is 2 or 3)
        {
            foreach (var line in options.EnvironmentVariables ?? new List<string>())
            {
                var split = line.IndexOf('=');
                if (split <= 0) continue;
                var key = line[..split].Trim();
                if (key.Length == 0) continue;
                values[key] = line[(split + 1)..];
            }
        }

        if (compat.Length > 0) values["__COMPAT_LAYER"] = compat;

        var builder = new StringBuilder();
        foreach (var pair in values)
        {
            builder.Append(pair.Key).Append('=').Append(pair.Value).Append('\0');
        }

        builder.Append('\0');
        var bytes = Encoding.Unicode.GetBytes(builder.ToString());
        var pointer = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, pointer, bytes.Length);
        return new EnvironmentBlock(pointer, false);
    }

    public static string BuildCompatLayer(AdvancedRunOptions options)
    {
        var layers = new List<string>();
        switch (options.OsCompatMode)
        {
            case 1: layers.Add("WIN95"); break;
            case 2: layers.Add("WIN98"); break;
            case 3: layers.Add("NT4SP5"); break;
            case 4: layers.Add("WIN2000"); break;
            case 5: layers.Add("WINXPSP2"); break;
            case 6: layers.Add("WINXPSP3"); break;
            case 7: layers.Add("WIN2003SP1"); break;
            case 8: layers.Add("WIN2008SP1"); break;
            case 9: layers.Add("VISTA"); break;
            case 10: layers.Add("VISTASP1"); break;
            case 11: layers.Add("VISTASP2"); break;
            case 12: layers.Add("WIN7RTM"); break;
            case 13: layers.Add("WIN8RTM"); break;
        }

        if (options.CompatDisableVisualThemes) layers.Add("DISABLETHEMES");
        if (options.CompatDisableDesktopComp) layers.Add("DISABLEDWM");
        if (options.Compat640480) layers.Add("640X480");
        if (options.CompatDisableFullScreenOpt) layers.Add("DISABLEDXMAXIMIZEDWINDOWEDMODE");
        switch (options.CompatHighDpi)
        {
            case 1: layers.Add("HIGHDPIAWARE"); break;
            case 2: layers.Add("DPIUNAWARE"); break;
            case 3: layers.Add("GDIDPISCALING"); layers.Add("DPIUNAWARE"); break;
        }

        if (options.CompatColors == 1) layers.Add("256COLOR");
        if (options.CompatColors == 2) layers.Add("16COLOR");
        return string.Join(' ', layers.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (Pointer == IntPtr.Zero) return;
        if (_fromUserEnv) NativeMethods.DestroyEnvironmentBlock(Pointer);
        else Marshal.FreeHGlobal(Pointer);
        Pointer = IntPtr.Zero;
    }
}
