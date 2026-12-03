using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DesktopSearch;

internal readonly record struct RecordingAudioOptions(bool Microphone, bool SystemSound);

// Polls both WASAPI endpoints on the recorder thread and mixes them on the video clock.
internal sealed class RecordingAudio : IDisposable
{
    public const int SampleRate = 48_000;
    public const int Channels = 2;
    public const int BytesPerFrame = Channels * sizeof(short);
    public const long TicksPerSecond = TimeSpan.TicksPerSecond;
    public const long ReadDelay = 100 * TimeSpan.TicksPerMillisecond;

    private const int RingFrames = SampleRate * 2;
    private const int TimestampToleranceFrames = SampleRate / 200;
    private readonly int[] mix = new int[RingFrames * Channels];
    private readonly List<Endpoint> endpoints = [];
    private readonly List<string> warnings = [];
    private long framesWritten;

    public bool HasSources => endpoints.Count > 0;
    public string? Warning => warnings.Count > 0 ? string.Join("；", warnings) + "。" : null;

    public RecordingAudio(RecordingAudioOptions options)
    {
        if (options.SystemSound)
            OpenEndpoint("电脑声音", loopback: true);
        if (options.Microphone)
            OpenEndpoint("麦克风", loopback: false);
    }

    public void Start() => ProcessEndpoints(origin: null);

    public void Drain(long origin) => ProcessEndpoints(origin);

    public int ReadMixed(long until, Span<short> output, out long sampleTime, out long duration)
    {
        var frameCount = (int)Math.Clamp(ToFrames(until) - framesWritten, 0, output.Length / Channels);
        sampleTime = ToTicks(framesWritten);
        for (var frame = 0; frame < frameCount; frame++)
        {
            var ringIndex = (int)((framesWritten + frame) % RingFrames) * Channels;
            var outputIndex = frame * Channels;
            for (var channel = 0; channel < Channels; channel++)
            {
                output[outputIndex + channel] = (short)Math.Clamp(mix[ringIndex + channel], short.MinValue, short.MaxValue);
                mix[ringIndex + channel] = 0;
            }
        }
        framesWritten += frameCount;
        duration = ToTicks(framesWritten) - sampleTime;
        return frameCount * BytesPerFrame;
    }

    public static long ClockNow() => Stopwatch.GetElapsedTime(0).Ticks;

    private static long ToFrames(long ticks) => ticks * SampleRate / TicksPerSecond;

    private static long ToTicks(long frames) => frames * TicksPerSecond / SampleRate;

    private void OpenEndpoint(string label, bool loopback)
    {
        try
        {
            endpoints.Add(new Endpoint(label, loopback));
        }
        catch (Exception error) when (IsAudioError(error))
        {
            Warn(label, "无法录制", error);
        }
    }

    private void ProcessEndpoints(long? origin)
    {
        for (var index = endpoints.Count - 1; index >= 0; index--)
        {
            var endpoint = endpoints[index];
            try
            {
                if (origin is { } clockOrigin)
                    ReadPackets(endpoint, clockOrigin);
                else
                    endpoint.Start();
            }
            catch (Exception error) when (IsAudioError(error))
            {
                Warn(endpoint.Label, origin.HasValue ? "录制中断" : "无法录制", error);
                endpoint.Dispose();
                endpoints.RemoveAt(index);
            }
        }
    }

    private static bool IsAudioError(Exception error) => error is ExternalException or UnauthorizedAccessException;

    private void Warn(string label, string status, Exception error)
    {
        var reason = unchecked((uint)error.HResult) switch
        {
            0x80070005 => "Windows 拒绝访问",
            0x80070490 => "没有可用的默认设备",
            0x88890004 => "设备已断开或发生变化",
            0x8889000A => "设备正被独占使用",
            0x88890010 => "Windows 音频服务未运行",
            _ => $"设备错误 0x{error.HResult:X8}"
        };
        warnings.Add($"{label}{status}（{reason}）");
    }

    private unsafe void ReadPackets(Endpoint endpoint, long origin)
    {
        const uint discontinuity = 1;
        const uint silent = 2;
        const uint timestampError = 4;
        var capture = endpoint.Capture;
        Marshal.ThrowExceptionForHR(capture.GetNextPacketSize(out var nextPacket));
        while (nextPacket > 0)
        {
            Marshal.ThrowExceptionForHR(capture.GetBuffer(out var data, out var frameCount, out var flags, out _, out var timestamp));
            if (frameCount == 0)
                break;

            try
            {
                long firstFrame;
                var elapsed = ClockNow() - origin;
                if ((flags & timestampError) != 0 || timestamp == 0 ||
                    (long)timestamp - origin > elapsed + ReadDelay)
                {
                    firstFrame = ToFrames(elapsed) - frameCount;
                }
                else
                {
                    firstFrame = ToFrames((long)timestamp - origin);
                }

                var previousEnd = endpoint.NextFrame;
                // Small timestamp jitter must not create a gap or duplicate a packet.
                if (previousEnd is { } expected && (flags & discontinuity) == 0 &&
                    Math.Abs(firstFrame - expected) <= TimestampToleranceFrames)
                {
                    firstFrame = expected;
                }

                var end = firstFrame + frameCount;
                endpoint.NextFrame = Math.Max(previousEnd ?? end, end);
                if ((flags & silent) == 0 && data != IntPtr.Zero)
                {
                    var samples = new ReadOnlySpan<short>((void*)data, checked((int)frameCount * Channels));
                    var firstUnwritten = Math.Max(firstFrame, Math.Max(framesWritten, previousEnd ?? firstFrame));
                    var lastBuffered = Math.Min(end, framesWritten + RingFrames);
                    for (var frame = firstUnwritten; frame < lastBuffered; frame++)
                    {
                        var sourceIndex = (int)(frame - firstFrame) * Channels;
                        var ringIndex = (int)(frame % RingFrames) * Channels;
                        mix[ringIndex] += samples[sourceIndex];
                        mix[ringIndex + 1] += samples[sourceIndex + 1];
                    }
                }
            }
            finally
            {
                Marshal.ThrowExceptionForHR(capture.ReleaseBuffer(frameCount));
            }

            Marshal.ThrowExceptionForHR(capture.GetNextPacketSize(out nextPacket));
        }
    }

    public void Dispose()
    {
        foreach (var endpoint in endpoints)
            endpoint.Dispose();
    }

    private sealed class Endpoint : IDisposable
    {
        private const uint Loopback = 0x00020000;
        private const uint NoPersist = 0x00080000;
        private const uint AutoConvertPcm = 0x80000000;
        private const uint SrcDefaultQuality = 0x08000000;
        private const uint ClsctxAll = 23;
        private readonly IAudioClient client;

        public string Label { get; }
        public IAudioCaptureClient Capture { get; }
        public long? NextFrame { get; set; }

        public Endpoint(string label, bool loopback)
        {
            Label = label;
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            IMMDevice? device = null;
            IAudioClient? audioClient = null;
            try
            {
                const int multimediaRole = 1;
                Marshal.ThrowExceptionForHR(enumerator.GetDefaultAudioEndpoint(loopback ? 0 : 1, multimediaRole, out device));
                var clientId = typeof(IAudioClient).GUID;
                Marshal.ThrowExceptionForHR(device.Activate(in clientId, ClsctxAll, IntPtr.Zero, out audioClient));

                var format = new WaveFormat
                {
                    FormatTag = 1,
                    Channels = Channels,
                    SampleRate = SampleRate,
                    AverageBytesPerSecond = SampleRate * BytesPerFrame,
                    BlockAlignment = BytesPerFrame,
                    BitsPerSample = sizeof(short) * 8
                };
                var flags = AutoConvertPcm | SrcDefaultQuality | NoPersist;
                if (loopback)
                    flags |= Loopback;
                Marshal.ThrowExceptionForHR(audioClient.Initialize(0, flags, TicksPerSecond / 2, 0, in format, IntPtr.Zero));

                var captureId = typeof(IAudioCaptureClient).GUID;
                Marshal.ThrowExceptionForHR(audioClient.GetService(in captureId, out var capture));
                Capture = capture;
                client = audioClient;
                audioClient = null;
            }
            finally
            {
                if (audioClient is not null)
                    Marshal.ReleaseComObject(audioClient);
                if (device is not null)
                    Marshal.ReleaseComObject(device);
                Marshal.ReleaseComObject(enumerator);
            }
        }

        public void Start() => Marshal.ThrowExceptionForHR(client.Start());

        public void Dispose()
        {
            client.Stop();
            Marshal.ReleaseComObject(Capture);
            Marshal.ReleaseComObject(client);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        public ushort FormatTag, Channels;
        public uint SampleRate, AverageBytesPerSecond;
        public ushort BlockAlignment, BitsPerSample, ExtraSize;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints();
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(in Guid iid, uint clsctx, IntPtr activationParameters, out IAudioClient client);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint flags, long bufferDuration, long period, in WaveFormat format, IntPtr sessionGuid);
        [PreserveSig] int GetBufferSize();
        [PreserveSig] int GetStreamLatency();
        [PreserveSig] int GetCurrentPadding();
        [PreserveSig] int IsFormatSupported();
        [PreserveSig] int GetMixFormat();
        [PreserveSig] int GetDevicePeriod();
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle();
        [PreserveSig] int GetService(in Guid iid, out IAudioCaptureClient client);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }
}
