using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace DeepSeekCHAN.Services.Imaging.Native;

public static class DiscDeviceService
{
    private const uint StgmRead = 0;
    private const uint StgmShareDenyWrite = 0x20;
    private const uint FileAttributeNormal = 0x80;

    public static Task<IReadOnlyList<DiscDeviceInfo>> ListAsync(CancellationToken cancellationToken)
        => Task.Run(() => (IReadOnlyList<DiscDeviceInfo>)ListCore(cancellationToken), cancellationToken);

    private static List<DiscDeviceInfo> ListCore(CancellationToken cancellationToken)
    {
        var devices = new List<DiscDeviceInfo>();
        dynamic? master = null;
        try
        {
            var type = Type.GetTypeFromProgID("IMAPI2.MsftDiscMaster2")
                ?? throw new NativeImagingException("L.Imaging.Error.NativeUnavailable", "IMAPI2 is not registered.");
            master = Activator.CreateInstance(type)!;
            var count = (int)master.Count;
            for (var i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = (string)master[i];
                dynamic? recorder = null;
                try
                {
                    var recorderType = Type.GetTypeFromProgID("IMAPI2.MsftDiscRecorder2")!;
                    recorder = Activator.CreateInstance(recorderType)!;
                    recorder.InitializeDiscorder(id);
                    var vendor = SafeString(() => (string)recorder.VendorId);
                    var product = SafeString(() => (string)recorder.ProductId);
                    var volumePaths = ReadVolumePaths(recorder);
                    var display = string.Join(" ", new[] { vendor, product }.Where(s => !string.IsNullOrWhiteSpace(s)));
                    if (string.IsNullOrWhiteSpace(display))
                    {
                        display = id;
                    }

                    devices.Add(new DiscDeviceInfo(id, display, volumePaths.FirstOrDefault() ?? string.Empty, vendor, product));
                }
                catch
                {
                    // 单个设备初始化失败不应阻止其它设备列出。
                }
                finally
                {
                    Release(recorder);
                }
            }
        }
        catch (NativeImagingException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new NativeImagingException("L.Imaging.Error.DeviceEnumeration", ex.Message);
        }
        finally
        {
            Release(master);
        }

        return devices;
    }

    public static Task WriteImageAsync(
        string deviceId,
        string imagePath,
        int speed,
        int copies,
        bool eject,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
        => Task.Run(() => WriteCore(deviceId, imagePath, speed, copies, eject, progress, cancellationToken), cancellationToken);

    private static void WriteCore(
        string deviceId,
        string imagePath,
        int speed,
        int copies,
        bool eject,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(imagePath))
        {
            throw new NativeImagingException("L.Imaging.Error.ImageMissing", imagePath);
        }

        dynamic? recorder = null;
        dynamic? data = null;
        try
        {
            var recorderType = Type.GetTypeFromProgID("IMAPI2.MsftDiscRecorder2")
                ?? throw new NativeImagingException("L.Imaging.Error.NativeUnavailable", "IMAPI2 is not registered.");
            recorder = Activator.CreateInstance(recorderType)!;
            recorder.InitializeDiscorder(deviceId);

            var dataType = Type.GetTypeFromProgID("IMAPI2.MsftDiscFormat2Data")
                ?? throw new NativeImagingException("L.Imaging.Error.NativeUnavailable", "IMAPI2 is not registered.");
            data = Activator.CreateInstance(dataType)!;
            data.Recorder = recorder;
            data.ClientName = "DeepSeekCHAN";
            TrySet(() => data.ForceMediaToBeClosed = true);
            if (speed > 0)
            {
                TrySet(() => data.SetWriteSpeed(speed, false));
            }

            using var registration = cancellationToken.Register(() =>
            {
                try { data.CancelWrite(0); } catch { }
            });

            var total = Math.Max(1, copies);
            for (var copy = 1; copy <= total; copy++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report("copy:" + copy + "/" + total);
                using var input = NativeFileStream.OpenRead(imagePath);
                data.Write(input.Stream);
            }

            progress?.Report("finalizing");
            if (eject)
            {
                TrySet(() => recorder.EjectMedia());
            }

            progress?.Report("done");
        }
        catch (NativeImagingException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new NativeImagingException("L.Imaging.Error.Write", ex.Message);
        }
        finally
        {
            Release(data);
            Release(recorder);
        }
    }

    public static Task EraseAsync(string deviceId, IProgress<string>? progress, CancellationToken cancellationToken)
        => Task.Run(() =>
        {
            dynamic? recorder = null;
            dynamic? erase = null;
            try
            {
                var recorderType = Type.GetTypeFromProgID("IMAPI2.MsftDiscRecorder2")!;
                recorder = Activator.CreateInstance(recorderType)!;
                recorder.InitializeDiscorder(deviceId);

                var eraseType = Type.GetTypeFromProgID("IMAPI2.MsftDiscFormat2Erase")
                    ?? throw new NativeImagingException("L.Imaging.Error.NativeUnavailable", "IMAPI2 is not registered.");
                erase = Activator.CreateInstance(eraseType)!;
                erase.Recorder = recorder;
                erase.ClientName = "DeepSeekCHAN";
                progress?.Report("erase");
                erase.EraseMedia();
                progress?.Report("done");
            }
            catch (NativeImagingException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new NativeImagingException("L.Imaging.Error.Erase", ex.Message);
            }
            finally
            {
                Release(erase);
                Release(recorder);
            }
        }, cancellationToken);

    public static Task EjectAsync(string deviceId, CancellationToken cancellationToken)
        => Task.Run(() =>
        {
            dynamic? recorder = null;
            try
            {
                var recorderType = Type.GetTypeFromProgID("IMAPI2.MsftDiscRecorder2")!;
                recorder = Activator.CreateInstance(recorderType)!;
                recorder.InitializeDiscorder(deviceId);
                recorder.EjectMedia();
            }
            catch (Exception ex)
            {
                throw new NativeImagingException("L.Imaging.Error.Eject", ex.Message);
            }
            finally
            {
                Release(recorder);
            }
        }, cancellationToken);

    private static string SafeString(Func<string> value)
    {
        try { return value() ?? string.Empty; } catch { return string.Empty; }
    }

    private static string[] ReadVolumePaths(dynamic recorder)
    {
        try
        {
            var raw = recorder.VolumePathNames;
            if (raw is Array array)
            {
                return array.Cast<object?>().Select(o => o?.ToString()).Where(s => !string.IsNullOrWhiteSpace(s)).Cast<string>().ToArray();
            }
        }
        catch
        {
            // 无介质时部分驱动程序会抛异常。
        }

        return Array.Empty<string>();
    }

    private static void TrySet(Action action)
    {
        try { action(); } catch { }
    }

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
        {
            Marshal.FinalReleaseComObject(value);
        }
    }

    private sealed class NativeFileStream : IDisposable
    {
        private NativeFileStream(IStream stream) { Stream = stream; }
        public IStream Stream { get; }

        public static NativeFileStream OpenRead(string path)
        {
            var hr = SHCreateStreamOnFileEx(path, StgmRead | StgmShareDenyWrite, FileAttributeNormal, false, IntPtr.Zero, out var stream);
            if (hr != 0)
            {
                Marshal.ThrowExceptionForHR((int)hr);
            }

            return new NativeFileStream(stream);
        }

        public void Dispose()
        {
            if (Marshal.IsComObject(Stream))
            {
                Marshal.FinalReleaseComObject(Stream);
            }
        }
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern uint SHCreateStreamOnFileEx(
        string pszFile,
        uint grfMode,
        uint dwAttributes,
        bool fCreate,
        IntPtr pstmTemplate,
        out IStream ppstm);
}
