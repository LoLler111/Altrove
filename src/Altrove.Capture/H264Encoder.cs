using System.Diagnostics;
using System.Runtime.InteropServices;
using Altrove.Capture.Native;
using Altrove.Core.Protocol;
using Altrove.Core.Streaming;
using Altrove.Core.Video;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

namespace Altrove.Capture;

public sealed record EncoderCandidate(string Name, bool IsHardware, string? VendorId);

/// <summary>
/// H.264, or HEVC where asked and available, through a Media Foundation encoder: the GPU's hardware encoder (AMD AMF,
/// NVIDIA NVENC, Intel Quick Sync) fed with GPU textures, or Microsoft's software encoder fed from memory.
/// Tuned for screen streaming: low-latency mode, CBR, no B-frames, frames encoded one at a time.
/// HEVC uses the same codec settings (ICodecAPI's rate, GOP and latency keys are common to both); a PC without an HEVC
/// encoder that takes them gets H.264, and the frames say so (<see cref="EncodedFrame.Codec"/>).
/// </summary>
public sealed class H264Encoder : IDisposable
{
    private static readonly Guid VideoEncoderCategory = new("f79eac7d-e545-4387-bdee-d647d7bde42a");
    private static readonly Guid MediaTypeVideo = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid FormatNv12 = new("3231564E-0000-0010-8000-00AA00389B71");
    private static readonly Guid FormatH264 = new("34363248-0000-0010-8000-00AA00389B71");
    private static readonly Guid FormatHevc = new("43564548-0000-0010-8000-00AA00389B71");

    private static readonly Guid MtMajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid MtSubtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MtFrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid MtFrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static readonly Guid MtPixelAspectRatio = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    private static readonly Guid MtInterlaceMode = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    private static readonly Guid MtAvgBitrate = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    private static readonly Guid MtMpeg2Profile = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
    private static readonly Guid MtDefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid MtNominalRange = new("c21b8ee5-b956-4071-8daf-325edf5cab11");

    private static readonly Guid TransformAsync = new("f81a699a-649a-497d-8c73-29f8fed6ad7a");
    private static readonly Guid TransformAsyncUnlock = new("e5666d6b-3422-4eb6-a421-da7db1f8e207");
    private static readonly Guid LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    private static readonly Guid FriendlyName = new("314ffbae-5b41-4c95-9c19-4e7d586face3");
    private static readonly Guid HardwareVendorId = new("3aecb0cc-035b-4bcc-8185-2b8d551ef3af");

    private static readonly Guid CodecRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    private static readonly Guid CodecMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    private static readonly Guid CodecLowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    private static readonly Guid CodecGopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    private static readonly Guid CodecBPictureCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    private static readonly Guid CodecQualityVsSpeed = new("98332df8-03cd-476b-89fa-3f9e442dec9f");
    private static readonly Guid CodecForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");

    private const uint EnumSync = 0x01, EnumHardware = 0x04, EnumSortAndFilter = 0x40;
    private const int ProfileMain = 77;
    private const int ProfileHevcMain = 1; // eAVEncH265VProfile_Main_420_8
    private const int InterlaceProgressive = 2;
    private const int RateControlCbr = 0;
    private const int RateControlPeakConstrainedVbr = 1;
    private static readonly Guid CodecMaxBitRate = new("9651eae4-39b9-4ebf-85ef-d7f444ec7465");
    private const int OutputProvidesSamples = 0x100, OutputCanProvideSamples = 0x200;

    private const int NeedMoreInput = unchecked((int)0xC00D6D72);
    private const int StreamChange = unchecked((int)0xC00D6D61);
    private const int NotAccepting = unchecked((int)0xC00D36B5);

    private static readonly object StartupLock = new();
    private static bool _started;

    private readonly GraphicsDevice _device;
    private readonly EncoderSettings _settings;
    private readonly IMFActivate _activate;
    private readonly IMFTransform _transform;
    private readonly IMFMediaEventGenerator? _events;
    private readonly IMFDXGIDeviceManager? _manager;
    private readonly IntPtr _codecApi;
    private readonly ParameterSetCache _parameterSets;
    // The frames going in and the turns between input and output (tested in Core).
    private readonly EncoderFeed<(Nv12Frame Frame, long Time)> _feed = new();
    // One thread puts frames in and takes them out; with asynchronous encoders another listens to their events, so a
    // frame that is ready never waits behind a request for the next one.
    private Thread? _thread, _eventThread;
    private volatile bool _stopping;
    private volatile bool _keyframeRequested = true;
    private long _lastSubmittedTime = -1;
    private ID3D11Texture2D? _readback;

    // Test hook (altrove-cli --simulate-failure): the next encoders created fail after a few frames, the way
    // Intel Quick Sync does on some laptops, so the recovery can be tried on a PC whose encoder works.
    private static int _simulatedFailures;
    private static volatile bool _simulatedStall;
    private const int SimulatedFailureFrame = 30;
    private readonly bool _simulateFailure = TakeSimulatedFailure();
    private readonly bool _simulateStall = _simulatedStall;
    private int _framesIn;

    /// <summary>
    /// Makes the next <paramref name="count"/> encoders fail with E_UNEXPECTED after a few frames, or, with
    /// <paramref name="stall"/>, go silent: frames in, nothing out, no error.
    /// </summary>
    public static void SimulateFailures(int count, bool stall = false)
    {
        _simulatedStall = stall;
        Volatile.Write(ref _simulatedFailures, count);
    }

    private static bool TakeSimulatedFailure()
    {
        while (true)
        {
            var left = Volatile.Read(ref _simulatedFailures);
            if (left <= 0)
                return false;
            if (Interlocked.CompareExchange(ref _simulatedFailures, left - 1, left) == left)
                return true;
        }
    }

    private H264Encoder(GraphicsDevice device, EncoderSettings settings, IMFActivate activate, bool hardware, string name, string codec)
    {
        _device = device;
        _settings = settings;
        Codec = codec;
        _parameterSets = new ParameterSetCache(codec);
        BitrateKbps = settings.BitrateKbps;
        _activate = activate;
        IsHardware = hardware;
        Name = name;
        _transform = activate.ActivateObject<IMFTransform>();
        try
        {
            var attributes = _transform.Attributes;
            if (hardware || GetUInt32(attributes, TransformAsync) != 0)
            {
                attributes.Set(TransformAsyncUnlock, 1u);
                _events = _transform.QueryInterface<IMFMediaEventGenerator>();
            }
            attributes.Set(LowLatency, 1u);

            if (hardware)
            {
                _manager = MediaFactory.MFCreateDXGIDeviceManager();
                _manager.ResetDevice(device.Device).CheckError();
                _transform.ProcessMessage(TMessageType.MessageSetD3DManager, (UIntPtr)(nuint)_manager.NativePointer);
            }

            if (Marshal.QueryInterface(_transform.NativePointer, Interop.IidCodecApi, out _codecApi) != 0)
                _codecApi = IntPtr.Zero;
            ConfigureCodec();
            SetMediaTypes();
            if (_codecApi != IntPtr.Zero)
            {
                // Some encoders reset the rates when the media types are set: say them again.
                Interop.CodecSetUInt32(_codecApi, CodecMeanBitRate, (uint)settings.BitrateKbps * 1000);
                if (RateControl == "VBR")
                    Interop.CodecSetUInt32(_codecApi, CodecMaxBitRate, PeakBitrate);
            }

            _transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            _transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
        }
        catch
        {
            Release();
            throw;
        }
    }

    public string Name { get; }
    public bool IsHardware { get; }

    /// <summary><see cref="Altrove.Core.Protocol.VideoCodecs.H264"/> or <see cref="Altrove.Core.Protocol.VideoCodecs.Hevc"/>.</summary>
    public string Codec { get; }

    /// <summary>"VBR" (peak-constrained), "CBR", or "" when the encoder exposes no rate settings.</summary>
    public string RateControl { get; private set; } = "";

    // Up to 1.5× the mean for a moment, e.g. an IDR after a still screen.
    private uint PeakBitrate => PeakFor(_settings.BitrateKbps);

    private static uint PeakFor(int kbps) => (uint)(kbps * 1500L);

    // A new mean bitrate asked by the adaptive bitrate, applied on the encoder's thread before the next frame; 0 = none.
    private volatile int _requestedKbps;

    /// <summary>The mean bitrate in use, after any change made while encoding.</summary>
    public int BitrateKbps { get; private set; }

    /// <summary>Changes of bitrate the encoder refused (it keeps the old one).</summary>
    public int RefusedBitrateChanges { get; private set; }

    /// <summary>Asks for another mean bitrate from the next frame on; encoders without ICodecAPI ignore it.</summary>
    public void SetBitrate(int kbps)
    {
        if (kbps > 0)
            _requestedKbps = kbps;
    }

    private void ApplyRequestedBitrate()
    {
        var kbps = _requestedKbps;
        if (kbps == 0 || _codecApi == IntPtr.Zero)
            return;
        _requestedKbps = 0;
        if (kbps == BitrateKbps)
            return;
        // The mean must never go over the peak: raise the peak first going up, lower it last going down.
        var vbr = RateControl == "VBR";
        if (vbr && kbps > BitrateKbps)
            Interop.CodecSetUInt32(_codecApi, CodecMaxBitRate, PeakFor(kbps));
        if (Interop.CodecSetUInt32(_codecApi, CodecMeanBitRate, (uint)kbps * 1000) < 0)
        {
            RefusedBitrateChanges++;
            if (vbr && kbps > BitrateKbps)
                Interop.CodecSetUInt32(_codecApi, CodecMaxBitRate, PeakFor(BitrateKbps));
            return;
        }
        if (vbr && kbps < BitrateKbps)
            Interop.CodecSetUInt32(_codecApi, CodecMaxBitRate, PeakFor(kbps));
        BitrateKbps = kbps;
    }

    /// <summary>True when the encoder takes GPU textures; otherwise frames go through system memory.</summary>
    public bool TakesTextures => IsHardware;

    public event Action<EncodedFrame>? FrameEncoded;
    public event Action<Exception>? Failed;

    /// <summary>The encoders of <paramref name="codec"/> on this PC (H.264 by default), hardware first.</summary>
    public static IReadOnlyList<EncoderCandidate> List(string codec = Altrove.Core.Protocol.VideoCodecs.H264)
    {
        EnsureStarted();
        var result = new List<EncoderCandidate>();
        foreach (var (activate, hardware) in Enumerate(null, codec))
        {
            using (activate)
                result.Add(new EncoderCandidate(NameOf(activate, hardware, codec), hardware, GetString(activate, HardwareVendorId)));
        }
        // The AMD driver registers its encoder twice; one line is enough.
        return result.Distinct().ToList();
    }

    /// <summary>
    /// True when the PC has a hardware HEVC encoder, the only kind worth streaming with (Windows' own software HEVC
    /// encoder, where there is one, is too slow for this). Asked once: the answer does not change while Altrove runs.
    /// </summary>
    public static bool HasHardwareHevc => LazyHasHevc.Value;

    /// <summary>
    /// True when the PC has a hardware H.264 encoder. Without one every frame is encoded by the processor, which on a
    /// weak PC does not keep up beyond 720p at 30 fps (MainViewModel starts there, ReceiverStream.FpsLimits caps at 60).
    /// </summary>
    public static bool HasHardwareH264 => LazyHasH264.Value;

    private static readonly Lazy<bool> LazyHasH264 = new(() =>
    {
        try
        {
            return List().Any(c => c.IsHardware);
        }
        catch (Exception ex) when (ex is SharpGenException or COMException)
        {
            return false;
        }
    });

    private static readonly Lazy<bool> LazyHasHevc = new(() =>
    {
        try
        {
            return List(Altrove.Core.Protocol.VideoCodecs.Hevc).Any(c => c.IsHardware);
        }
        catch (Exception ex) when (ex is SharpGenException or COMException)
        {
            return false;
        }
    });

    /// <summary>
    /// The best encoder that accepts these settings: the hardware one of the capturing GPU if it can take
    /// GPU frames, else any other that works, else software. Encoders named in <paramref name="skip"/>
    /// (they broke while streaming) are left out. Throws when none can be set up.
    /// </summary>
    /// <remarks>
    /// With <see cref="EncoderSettings.Codec"/> HEVC the hardware HEVC encoders come first (only hardware: see
    /// <see cref="HasHardwareHevc"/>); when none of them works, the H.264 ones as usual.
    /// </remarks>
    public static H264Encoder Create(GraphicsDevice device, EncoderSettings settings, bool texturesAvailable, bool preferSoftware = false,
        IReadOnlySet<string>? skip = null)
    {
        EnsureStarted();
        var vendor = $"VEN_{device.VendorId:X4}";
        var errors = new List<string>();
        var hardwareAllowed = texturesAvailable && !preferSoftware && !device.IsSoftware;
        var candidates = new List<(IMFActivate Activate, bool Hardware, string Codec)>();
        if (settings.Codec == Altrove.Core.Protocol.VideoCodecs.Hevc && hardwareAllowed)
            candidates.AddRange(Enumerate(vendor, Altrove.Core.Protocol.VideoCodecs.Hevc).Where(c => c.Hardware)
                .Select(c => (c.Activate, c.Hardware, Altrove.Core.Protocol.VideoCodecs.Hevc)));
        candidates.AddRange(Enumerate(vendor, Altrove.Core.Protocol.VideoCodecs.H264).Where(c => !c.Hardware || hardwareAllowed)
            .Select(c => (c.Activate, c.Hardware, Altrove.Core.Protocol.VideoCodecs.H264)));
        try
        {
            foreach (var (activate, hardware, codec) in candidates)
            {
                var name = NameOf(activate, hardware, codec);
                if (skip?.Contains(name) == true)
                {
                    errors.Add($"{name}: già fallito durante la trasmissione");
                    continue;
                }
                try
                {
                    var encoder = new H264Encoder(device, settings, activate, hardware, name, codec);
                    candidates.RemoveAll(c => ReferenceEquals(c.Activate, activate));
                    return encoder;
                }
                catch (Exception ex) when (ex is SharpGenException or COMException or InvalidCastException)
                {
                    errors.Add($"{name}: {ex.Message}");
                }
            }
        }
        finally
        {
            foreach (var (activate, _, _) in candidates)
                activate.Dispose();
        }
        throw new InvalidOperationException("Nessun encoder video utilizzabile. " + string.Join(" | ", errors));
    }

    private static List<(IMFActivate Activate, bool Hardware)> Enumerate(string? preferredVendor, string codec = Altrove.Core.Protocol.VideoCodecs.H264)
    {
        var input = new RegisterTypeInfo { GuidMajorType = MediaTypeVideo, GuidSubtype = FormatNv12 };
        var output = new RegisterTypeInfo { GuidMajorType = MediaTypeVideo, GuidSubtype = codec == Altrove.Core.Protocol.VideoCodecs.Hevc ? FormatHevc : FormatH264 };
        var hardware = Find(VideoEncoderCategory, EnumHardware | EnumSortAndFilter, input, output);
        // The capturing GPU's own encoder first, so frames never leave the card.
        hardware = hardware
            .OrderByDescending(a => preferredVendor is not null && string.Equals(GetString(a, HardwareVendorId), preferredVendor, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var software = Find(VideoEncoderCategory, EnumSync | EnumSortAndFilter, input, output);
        return hardware.Select(a => (a, true)).Concat(software.Select(a => (a, false))).ToList();
    }

    /// <summary>MFTEnumEx, empty instead of null when nothing matches (a PC without a hardware encoder).</summary>
    internal static List<IMFActivate> Find(Guid category, uint flags, RegisterTypeInfo input, RegisterTypeInfo output)
    {
        IMFActivateCollection? found;
        try
        {
            found = MediaFactory.MFTEnumEx(category, flags, input, output);
        }
        catch (SharpGenException)
        {
            return [];
        }
        if (found is null)
            return [];
        // The collection releases its items when disposed: keep our own reference to each.
        using (found)
        {
            return found
                .Where(a => a is not null && a.NativePointer != IntPtr.Zero)
                .Select(a =>
                {
                    Marshal.AddRef(a.NativePointer);
                    return new IMFActivate(a.NativePointer);
                })
                .ToList();
        }
    }

    private static string NameOf(IMFActivate activate, bool hardware, string codec) =>
        (GetString(activate, FriendlyName) ?? (codec == Altrove.Core.Protocol.VideoCodecs.Hevc ? "HEVC" : "H.264")) + (hardware ? " (hardware)" : " (software)");

    private static string? GetString(IMFAttributes attributes, Guid key)
    {
        try
        {
            return attributes.GetString(key);
        }
        catch (SharpGenException)
        {
            return null;
        }
    }

    private static uint GetUInt32(IMFAttributes attributes, Guid key)
    {
        try
        {
            return attributes.GetUInt32(key);
        }
        catch (SharpGenException)
        {
            return 0;
        }
    }

    private static void EnsureStarted()
    {
        lock (StartupLock)
        {
            if (_started)
                return;
            MediaFactory.MFStartup(false).CheckError();
            _started = true;
        }
    }

    private void ConfigureCodec()
    {
        if (_codecApi == IntPtr.Zero)
            return;
        // Each is best effort: encoders accept different subsets, and the defaults still work.
        // Peak-constrained VBR, not CBR: in CBR the AMD encoder pads every frame with filler data to hold
        // the rate (29% of the stream in the first test on the RX 6750 XT), bandwidth that carries nothing.
        // The peak keeps keyframes from flooding the network; encoders that refuse it fall back to CBR.
        if (Interop.CodecSetUInt32(_codecApi, CodecRateControlMode, RateControlPeakConstrainedVbr) >= 0)
        {
            RateControl = "VBR";
            Interop.CodecSetUInt32(_codecApi, CodecMaxBitRate, PeakBitrate);
        }
        else
        {
            Interop.CodecSetUInt32(_codecApi, CodecRateControlMode, RateControlCbr);
            RateControl = "CBR";
        }
        Interop.CodecSetUInt32(_codecApi, CodecMeanBitRate, (uint)_settings.BitrateKbps * 1000);
        Interop.CodecSetBool(_codecApi, CodecLowLatencyMode, true);
        Interop.CodecSetUInt32(_codecApi, CodecBPictureCount, 0);
        // Receivers ask for an IDR when they need one; a long GOP keeps the bitrate for the picture.
        Interop.CodecSetUInt32(_codecApi, CodecGopSize, (uint)Math.Max(1, _settings.Fps * 5));
        // 0 is the fastest preset (AMF and NVENC map 0–33 to "speed", Quick Sync to its fastest target usage):
        // a few milliseconds less per frame for a little less detail at the same bitrate.
        Interop.CodecSetUInt32(_codecApi, CodecQualityVsSpeed, _settings.LowLatency ? 0u : IsHardware ? 50u : 15u);
    }

    // No one-frame rate-control buffer (VBV) in low latency: an IDR squeezed into one frame's bits ran out of them
    // halfway down the picture, the bottom rows came out as flat blocks (the taskbar gone), and on a still screen
    // nothing came after to mend them. The encoder keeps its own buffer.

    /// <summary>For the encoder's description: "" normally, "bassa latenza" with "Riduci la latenza al minimo".</summary>
    public string LatencyNote => _settings.LowLatency ? "bassa latenza" : "";

    private void SetMediaTypes()
    {
        var width = (uint)_settings.Width;
        var height = (uint)_settings.Height;

        using (var output = MediaFactory.MFCreateMediaType())
        {
            var hevc = Codec == Altrove.Core.Protocol.VideoCodecs.Hevc;
            output.Set(MtMajorType, MediaTypeVideo);
            output.Set(MtSubtype, hevc ? FormatHevc : FormatH264);
            output.Set(MtAvgBitrate, (uint)_settings.BitrateKbps * 1000);
            output.Set(MtFrameSize, MediaFactory.PackSize(width, height));
            output.Set(MtFrameRate, MediaFactory.PackRatio(_settings.Fps, 1));
            output.Set(MtPixelAspectRatio, MediaFactory.PackRatio(1, 1));
            output.Set(MtInterlaceMode, (uint)InterlaceProgressive);
            output.Set(MtMpeg2Profile, (uint)(hevc ? ProfileHevcMain : ProfileMain));
            _transform.SetOutputType(0, output, 0);
        }

        using var input = FindInputType() ?? MediaFactory.MFCreateMediaType();
        input.Set(MtMajorType, MediaTypeVideo);
        input.Set(MtSubtype, FormatNv12);
        input.Set(MtFrameSize, MediaFactory.PackSize(width, height));
        input.Set(MtFrameRate, MediaFactory.PackRatio(_settings.Fps, 1));
        input.Set(MtPixelAspectRatio, MediaFactory.PackRatio(1, 1));
        input.Set(MtInterlaceMode, (uint)InterlaceProgressive);
        input.Set(MtDefaultStride, width);
        input.Set(MtNominalRange, 2u); // 16-235, what both converters produce
        _transform.SetInputType(0, input, 0);
    }

    private IMFMediaType? FindInputType()
    {
        for (var i = 0; i < 32; i++)
        {
            IMFMediaType type;
            try
            {
                type = _transform.GetInputAvailableType(0, i);
            }
            catch (SharpGenException)
            {
                return null;
            }
            if (GetGuid(type, MtSubtype) == FormatNv12)
                return type;
            type.Dispose();
        }
        return null;
    }

    private static Guid GetGuid(IMFAttributes attributes, Guid key)
    {
        try
        {
            return attributes.GetGUID(key);
        }
        catch (SharpGenException)
        {
            return Guid.Empty;
        }
    }

    public void Start()
    {
        _thread = StartThread(EncodeLoop, "Altrove encoder");
        if (_events is not null)
            _eventThread = StartThread(EventLoop, "Altrove encoder events");
    }

    private static Thread StartThread(ThreadStart loop, string name)
    {
        var thread = new Thread(loop) { IsBackground = true, Name = name, Priority = ThreadPriority.AboveNormal };
        thread.Start();
        return thread;
    }

    /// <summary>
    /// Frames handed over since the encoder last produced output. Grows only while the screen changes, so a
    /// large number means the encoder went silent without reporting an error.
    /// </summary>
    public int FramesWithoutOutput => Volatile.Read(ref _framesWithoutOutput);

    private int _framesWithoutOutput;

    /// <summary>Hands the latest converted frame to the encoder; a frame not yet taken is replaced.</summary>
    public void Submit(Nv12Frame frame, long time100ns)
    {
        Interlocked.Increment(ref _framesWithoutOutput);
        _feed.Offer((frame, time100ns));
    }

    /// <summary>Never waits for the encoder nor for the capture: also called from the encoder's own thread.</summary>
    public void RequestKeyframe()
    {
        _keyframeRequested = true;
        // A still screen sends no new frames: wake the encoder so it re-encodes the last one.
        Repeat();
    }

    /// <summary>Encodes the last frame once more, unless a newer one is already waiting.</summary>
    /// <param name="time100ns">Its timestamp; by default just after the last one.</param>
    public void Repeat(long? time100ns = null) =>
        _feed.Repeat(last => (last.Frame, Math.Max(time100ns ?? 0, last.Time + 1)));

    /// <summary>What an asynchronous encoder wants or has ready, passed on to <see cref="EncodeLoop"/>.</summary>
    private void EventLoop()
    {
        try
        {
            while (!_stopping)
            {
                using var mediaEvent = _events!.GetEvent(0);
                switch (mediaEvent.EventType)
                {
                    case MediaEventTypes.TransformNeedInput:
                        _feed.InputWanted();
                        break;
                    case MediaEventTypes.TransformHaveOutput:
                        _feed.OutputReady();
                        break;
                    case MediaEventTypes.Error:
                        mediaEvent.Status.CheckError();
                        break;
                    case MediaEventTypes.TransformDrainComplete:
                        return;
                }
            }
        }
        catch (Exception ex) when (!_stopping)
        {
            Failed?.Invoke(ex);
        }
        catch (Exception)
        {
            // Shutting down: the encoder was torn down under the blocking GetEvent.
        }
    }

    private void EncodeLoop()
    {
        try
        {
            // An asynchronous encoder says when it wants a frame; a synchronous one always takes the next.
            var synchronous = _events is null;
            if (synchronous)
                _feed.InputWanted();
            while (!_stopping)
            {
                switch (_feed.Next(out var next))
                {
                    case EncoderStep.Stop:
                        return;
                    case EncoderStep.TakeOutput:
                        DrainOutput(single: true);
                        break;
                    case EncoderStep.GiveInput:
                        // Media Foundation wants timestamps that only go forward.
                        var time = Math.Max(next.Time, _lastSubmittedTime + 1);
                        _lastSubmittedTime = time;
                        Encode(next.Frame, time);
                        if (synchronous)
                        {
                            DrainOutput(single: false);
                            _feed.InputWanted();
                        }
                        break;
                }
            }
        }
        catch (Exception ex) when (!_stopping)
        {
            Failed?.Invoke(ex);
        }
        catch (Exception)
        {
            // Shutting down.
        }
    }

    private void Encode(Nv12Frame frame, long time)
    {
        if (_simulateFailure && ++_framesIn > SimulatedFailureFrame)
        {
            if (_simulateStall)
                return;
            throw new COMException("Guasto simulato dell'encoder (altrove-cli --simulate-failure)", unchecked((int)0x8000FFFF));
        }
        ApplyRequestedBitrate();
        if (_keyframeRequested && _codecApi != IntPtr.Zero)
        {
            _keyframeRequested = false;
            Interop.CodecSetUInt32(_codecApi, CodecForceKeyFrame, 1);
        }

        using var sample = MediaFactory.MFCreateSample();
        using var buffer = CreateInputBuffer(frame);
        sample.AddBuffer(buffer);
        sample.SampleTime = time;
        sample.SampleDuration = 10_000_000L / _settings.Fps;
        try
        {
            _transform.ProcessInput(0, sample, 0);
        }
        catch (SharpGenException ex) when (ex.HResult == NotAccepting && _events is null)
        {
            DrainOutput(single: false);
            _transform.ProcessInput(0, sample, 0);
        }
    }

    private IMFMediaBuffer CreateInputBuffer(Nv12Frame frame)
    {
        if (TakesTextures && frame.Texture is not null)
        {
            var buffer = MediaFactory.MFCreateDXGISurfaceBuffer(typeof(ID3D11Texture2D).GUID, frame.Texture, 0, false);
            using var buffer2D = buffer.QueryInterface<IMF2DBuffer>();
            buffer.CurrentLength = buffer2D.ContiguousLength;
            return buffer;
        }

        var length = frame.Width * frame.Height * 3 / 2;
        var memory = MediaFactory.MFCreateMemoryBuffer(length);
        memory.Lock(out var pointer, out _, out _);
        try
        {
            if (frame.Bytes is not null)
                Marshal.Copy(frame.Bytes, 0, pointer, length);
            else
                ReadBack(frame, pointer);
        }
        finally
        {
            memory.Unlock();
        }
        memory.CurrentLength = length;
        return memory;
    }

    /// <summary>Copies a GPU NV12 frame into memory for the software encoder.</summary>
    private unsafe void ReadBack(Nv12Frame frame, IntPtr destination)
    {
        if (_readback is null)
        {
            _readback = _device.Device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)frame.Width,
                Height = (uint)frame.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.NV12,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                CPUAccessFlags = CpuAccessFlags.Read,
            });
        }
        _device.Context.CopyResource(_readback, frame.Texture!);
        var mapped = _device.Context.Map(_readback, 0, MapMode.Read);
        try
        {
            var source = (byte*)mapped.DataPointer;
            var target = (byte*)destination;
            var pitch = (int)mapped.RowPitch;
            // Y plane, then the interleaved chroma plane, which starts right after Height rows.
            for (var row = 0; row < frame.Height * 3 / 2; row++)
                Buffer.MemoryCopy(source + row * pitch, target + row * frame.Width, frame.Width, frame.Width);
        }
        finally
        {
            _device.Context.Unmap(_readback, 0);
        }
    }

    // For encoders that write into the caller's sample (the software one): one sample, reused for every
    // output. A fresh 3 MB buffer per call was never given back and ran the process out of memory.
    private IMFSample? _outputSample;
    private IMFMediaBuffer? _outputBuffer;

    private void DrainOutput(bool single)
    {
        while (true)
        {
            var info = _transform.GetOutputStreamInfo(0);
            var providesSamples = (info.Flags & (OutputProvidesSamples | OutputCanProvideSamples)) != 0;
            IMFSample? ours = null;
            if (!providesSamples)
            {
                var size = Math.Max(info.Size, _settings.Width * _settings.Height * 3 / 2);
                if (_outputBuffer is null || _outputBuffer.MaxLength < size)
                {
                    _outputSample?.Dispose();
                    _outputBuffer?.Dispose();
                    _outputBuffer = MediaFactory.MFCreateMemoryBuffer(size);
                    _outputSample = MediaFactory.MFCreateSample();
                    _outputSample.AddBuffer(_outputBuffer);
                }
                _outputBuffer.CurrentLength = 0;
                ours = _outputSample;
            }

            var output = new OutputDataBuffer { StreamID = 0, Sample = ours! };
            var result = _transform.ProcessOutput(ProcessOutputFlags.None, 1, ref output, out _);
            output.Events?.Dispose();
            try
            {
                if (result.Code == NeedMoreInput)
                    return;
                if (result.Code == StreamChange)
                {
                    // The encoder changed its output format (some hardware does this after the first frame).
                    using var type = _transform.GetOutputAvailableType(0, 0);
                    _transform.SetOutputType(0, type, 0);
                    // An asynchronous encoder takes ProcessOutput only once per METransformHaveOutput and answers
                    // any other call with E_UNEXPECTED: Intel's does (AMD's let it pass). It signals the frame again.
                    if (single)
                        return;
                    continue;
                }
                result.CheckError();
                if (output.Sample is { } sample)
                    Emit(sample);
            }
            finally
            {
                // A sample the encoder made is ours to release; our own reused one stays.
                if (output.Sample is { } returned && !ReferenceEquals(returned, ours) && returned.NativePointer != ours?.NativePointer)
                    returned.Dispose();
            }
            if (single)
                return;
        }
    }

    private void Emit(IMFSample sample)
    {
        using var buffer = sample.ConvertToContiguousBuffer();
        buffer.Lock(out var pointer, out _, out var length);
        ReadOnlyMemory<byte> data;
        try
        {
            // Room for the packet header in front: the sender writes it there instead of copying the frame again.
            unsafe
            {
                data = VideoPacket.WithHeadroom(new ReadOnlySpan<byte>((void*)pointer, length));
            }
        }
        finally
        {
            buffer.Unlock();
        }
        if (data.Length == 0)
            return;
        Volatile.Write(ref _framesWithoutOutput, 0);
        var unit = _parameterSets.Complete(data);
        var keyframe = VideoBitstream.Describe(Codec, unit).HasIdr;
        FrameEncoded?.Invoke(new EncodedFrame(unit, sample.SampleTime / 10, keyframe, Codec));
    }

    public void Dispose()
    {
        _stopping = true;
        _feed.Stop();
        // First the thread that uses the encoder, then the events: shutting down unblocks the GetEvent they wait in.
        var stopped = Join(_thread, 2000);
        if (_events is not null)
        {
            try
            {
                using var shutdown = _transform.QueryInterface<IMFShutdown>();
                shutdown.Shutdown();
            }
            catch (Exception ex) when (ex is SharpGenException or InvalidCastException)
            {
            }
        }
        stopped |= Join(_thread, 500);
        stopped &= Join(_eventThread, 1000);
        // A thread still inside a driver that hangs would find the encoder freed under it, which ends the whole program:
        // better to leave this one encoder in memory.
        if (stopped)
            Release();
        else
            Debug.WriteLine($"{Name} did not stop in time: left as it is.");
    }

    private static bool Join(Thread? thread, int milliseconds) => thread is null || thread.Join(milliseconds);

    private void Release()
    {
        try
        {
            _transform.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero);
        }
        catch (SharpGenException)
        {
        }
        if (_codecApi != IntPtr.Zero)
            Marshal.Release(_codecApi);
        _readback?.Dispose();
        _outputSample?.Dispose();
        _outputBuffer?.Dispose();
        _events?.Dispose();
        _transform.Dispose();
        try
        {
            _activate.ShutdownObject();
        }
        catch (SharpGenException)
        {
        }
        _activate.Dispose();
        _manager?.Dispose();
    }
}
