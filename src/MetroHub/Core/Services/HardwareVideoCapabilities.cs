using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Media.Core;

namespace MetroHub.Core.Services;

/// <summary>
/// Probes local GPU D3D11 decoder profiles and Media Foundation decoder registrations once
/// so online streams stay on hardware-accelerated video codecs.
/// </summary>
internal readonly record struct HardwareVideoCapabilities(
    bool HwAv1,
    bool MfAv1,
    bool HwHevc,
    bool MfHevc,
    bool HwVp9)
{
    private const int D3DDriverTypeHardware = 1;
    private const uint D3D11CreateDeviceVideoSupport = 0x0800;
    private const uint D3D11SdkVersion = 7;

    private static readonly Guid IidID3D11VideoDevice = new("10EC4D5B-975A-4689-B9E4-D0AAC30FE333");
    private static readonly Guid ProfileAv1Main = new("B8BE4CCB-CF53-46BA-8D59-D6B8A6DA5D2A");
    private static readonly Guid ProfileHevcMain = new("5B11D51B-2F4C-4452-BCC3-09F2A1160CC0");
    private static readonly Guid ProfileVp9Profile0 = new("463707F8-A1D0-4585-876D-83AA6D60B89E");
    // MFVideoFormat_AV1 ('AV01') is absent from CodecSubtypes in Windows 10 SDK 19041.
    private const string VideoFormatAv1Subtype = "{31305641-0000-0010-8000-00AA00389B71}";

    private static readonly Lazy<HardwareVideoCapabilities> _current = new(ProbeOnce);
    public static HardwareVideoCapabilities Current => _current.Value;

    public bool CanHardwareDecodeAv1 => HwAv1 && MfAv1;
    public bool CanHardwareDecodeHevc => HwHevc && MfHevc;

    private static HardwareVideoCapabilities ProbeOnce()
    {
        (bool hwAv1, bool hwHevc, bool hwVp9) = ProbeD3D11Profiles();
        (bool mfAv1, bool mfHevc) = Task.Run(ProbeMediaFoundationDecodersAsync).GetAwaiter().GetResult();

        var caps = new HardwareVideoCapabilities(hwAv1, mfAv1, hwHevc, mfHevc, hwVp9);
        VideoWallpaperLog.Info(
            "Resolve",
            "Caps",
            $"hwAv1={caps.HwAv1}  mfAv1={caps.MfAv1}  hwHevc={caps.HwHevc}  mfHevc={caps.MfHevc}  hwVp9={caps.HwVp9}");
        return caps;
    }

    private static (bool HwAv1, bool HwHevc, bool HwVp9) ProbeD3D11Profiles()
    {
        IntPtr devicePtr = IntPtr.Zero;
        IntPtr videoDevicePtr = IntPtr.Zero;
        try
        {
            int hr = D3D11CreateDevice(
                IntPtr.Zero,
                D3DDriverTypeHardware,
                IntPtr.Zero,
                D3D11CreateDeviceVideoSupport,
                IntPtr.Zero,
                0,
                D3D11SdkVersion,
                out devicePtr,
                out _,
                out IntPtr contextPtr);
            if (contextPtr != IntPtr.Zero)
            {
                Marshal.Release(contextPtr);
            }
            if (hr < 0 || devicePtr == IntPtr.Zero)
            {
                return (false, false, false);
            }

            Guid iid = IidID3D11VideoDevice;
            hr = Marshal.QueryInterface(devicePtr, in iid, out videoDevicePtr);
            if (hr < 0 || videoDevicePtr == IntPtr.Zero)
            {
                return (false, false, false);
            }

            bool hwAv1 = false;
            bool hwHevc = false;
            bool hwVp9 = false;
            unsafe
            {
                void** vtable = *(void***)videoDevicePtr;
                // ID3D11VideoDevice: 0..2 IUnknown, 3..10 Create*, 11 GetVideoDecoderProfileCount, 12 GetVideoDecoderProfile
                var getProfileCount = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtable[11];
                var getProfile = (delegate* unmanaged[Stdcall]<IntPtr, uint, Guid*, int>)vtable[12];

                uint count = getProfileCount(videoDevicePtr);
                for (uint i = 0; i < count; i++)
                {
                    Guid profile;
                    if (getProfile(videoDevicePtr, i, &profile) < 0)
                    {
                        continue;
                    }

                    if (profile == ProfileAv1Main) hwAv1 = true;
                    else if (profile == ProfileHevcMain) hwHevc = true;
                    else if (profile == ProfileVp9Profile0) hwVp9 = true;
                }
            }

            return (hwAv1, hwHevc, hwVp9);
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "HardwareVideoCapabilities.ProbeD3D11Profiles");
            return (false, false, false);
        }
        finally
        {
            if (videoDevicePtr != IntPtr.Zero) Marshal.Release(videoDevicePtr);
            if (devicePtr != IntPtr.Zero) Marshal.Release(devicePtr);
        }
    }

    private static async Task<(bool MfAv1, bool MfHevc)> ProbeMediaFoundationDecodersAsync()
    {
        try
        {
            var query = new CodecQuery();
            var av1Task = query.FindAllAsync(CodecKind.Video, CodecCategory.Decoder, VideoFormatAv1Subtype).AsTask();
            var hevcTask = query.FindAllAsync(CodecKind.Video, CodecCategory.Decoder, CodecSubtypes.VideoFormatHevc).AsTask();
            await Task.WhenAll(av1Task, hevcTask).ConfigureAwait(false);
            return (av1Task.Result.Count > 0, hevcTask.Result.Count > 0);
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "HardwareVideoCapabilities.ProbeMediaFoundationDecodersAsync");
            return (false, false);
        }
    }

    [DllImport("d3d11.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        int driverType,
        IntPtr software,
        uint flags,
        IntPtr pFeatureLevels,
        uint featureLevels,
        uint sdkVersion,
        out IntPtr ppDevice,
        out int pFeatureLevel,
        out IntPtr ppImmediateContext);
}
