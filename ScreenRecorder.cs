using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace DesktopSearch;

internal readonly record struct ScreenCaptureRegion(int X, int Y, int Width, int Height);
internal readonly record struct RecordingResult(string? FilePath, string? AudioWarning, string? ErrorMessage = null);

internal sealed class ScreenRecorder : IDisposable
{
    private const uint MfVersion = 0x00020070;
    private const uint MfStartupNoSocket = 1;
    private const int Fps = 30;
    private const long FrameDuration100Ns = 10_000_000L / Fps;

    private static readonly Guid MF_MT_MAJOR_TYPE = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
    private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid MF_MT_SUBTYPE = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
    private static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFMediaType_Audio = new("73647561-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFAudioFormat_PCM = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFAudioFormat_AAC = new("00001610-0000-0010-8000-00AA00389B71");
    private static readonly Guid MF_MT_AUDIO_NUM_CHANNELS = new("37E48BF5-645E-4C5B-89DE-ADA9E29B696A");
    private static readonly Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new("5FAEEAE7-0290-4C31-9E8A-C534F68D9DBA");
    private static readonly Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new("F2DEB57F-40FA-4764-AA33-ED4F2D1FF669");
    private static readonly Guid MF_MT_AUDIO_AVG_BYTES_PER_SECOND = new("1AAB75C8-CFEF-451C-AB95-AC034B8E1731");
    private static readonly Guid MF_MT_AUDIO_BLOCK_ALIGNMENT = new("322DE230-9EEB-43BD-AB7A-FF412251541D");
    private static readonly Guid MF_MT_AVG_BITRATE = new("20332624-FB0D-4D9E-BD0D-CBF6786C102E");
    private static readonly Guid MF_MT_INTERLACE_MODE = new("E2724BB8-E676-4806-B4B2-A8D6EFB44CCD");
    private static readonly Guid MF_MT_FRAME_SIZE = new("1652C33D-D6B2-4012-B834-72030849A37D");
    private static readonly Guid MF_MT_FRAME_RATE = new("C459A2E8-3D2C-4E44-B132-FEE5156C7BB0");
    private static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("C6376A1E-8D0A-4027-BE45-6D9A0AD39BB6");
    private static readonly Guid MF_MT_DEFAULT_STRIDE = new("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");
    private static readonly Guid MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS = new("A634A91C-822B-41B9-A494-4DE4643612B0");

    private readonly object gate = new();
    private CancellationTokenSource? cts;
    private Task<RecordingResult>? worker;
    private volatile bool paused;
    private volatile bool showClickRipple = true;

    public bool IsRecording { get; private set; }
    public bool IsPaused => paused;
    public bool ShowClickRipple { get => showClickRipple; set => showClickRipple = value; }
    public string? CurrentFilePath { get; private set; }
    public DateTime StartedUtc { get; private set; }

    public bool TogglePause()
    {
        if (!IsRecording)
            return false;
        paused = !paused;
        return paused;
    }

    public event Action<string?>? Stopped;

    public void Start(ScreenCaptureRegion region, string outputPath, RecordingAudioOptions audioOptions)
    {
        lock (gate)
        {
            if (IsRecording)
                return;

            var width = Math.Max(64, region.Width & ~1);
            var height = Math.Max(64, region.Height & ~1);
            var normalized = new ScreenCaptureRegion(region.X, region.Y, width, height);

            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            cts = new CancellationTokenSource();
            CurrentFilePath = outputPath;
            StartedUtc = DateTime.UtcNow;
            paused = false;
            IsRecording = true;

            var token = cts.Token;
            worker = Task.Run(() => RecordLoop(normalized, outputPath, audioOptions, token));
        }
    }

    public async Task<RecordingResult> StopAsync()
    {
        Task<RecordingResult>? task;
        lock (gate)
        {
            if (!IsRecording)
                return default;
            cts?.Cancel();
            task = worker;
        }

        RecordingResult result = default;
        if (task is not null)
        {
            try { result = await task.ConfigureAwait(false); }
            catch (Exception error)
            {
                Debug.WriteLine(error);
                result = new RecordingResult(null, null, error.Message);
            }
        }

        lock (gate)
        {
            IsRecording = false;
            cts?.Dispose();
            cts = null;
            worker = null;
            CurrentFilePath = null;
        }

        Stopped?.Invoke(result.FilePath);
        return result;
    }

    public void Dispose()
    {
        try { cts?.Cancel(); }
        catch { }
    }

    private RecordingResult RecordLoop(ScreenCaptureRegion region, string outputPath,
        RecordingAudioOptions audioOptions, CancellationToken token)
    {
        var mfStarted = false;
        IMFAttributes? writerAttrs = null;
        IMFSinkWriter? writer = null;
        IMFMediaType? outType = null;
        IMFMediaType? inType = null;
        RecordingAudio? audio = null;
        IntPtr screenDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        IntPtr dibBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;
        var succeeded = false;

        try
        {
            Marshal.ThrowExceptionForHR(MFStartup(MfVersion, MfStartupNoSocket));
            mfStarted = true;

            Marshal.ThrowExceptionForHR(MFCreateAttributes(out writerAttrs, 1));
            writerAttrs.SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, 1);

            Marshal.ThrowExceptionForHR(MFCreateSinkWriterFromURL(outputPath, IntPtr.Zero, writerAttrs, out writer));

            var bitrate = (uint)Math.Clamp((long)region.Width * region.Height * 5L, 2_000_000L, 12_000_000L);
            Marshal.ThrowExceptionForHR(MFCreateMediaType(out outType));
            outType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
            outType.SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
            outType.SetUINT32(MF_MT_AVG_BITRATE, bitrate);
            outType.SetUINT32(MF_MT_INTERLACE_MODE, 2);
            outType.SetUINT64(MF_MT_FRAME_SIZE, PackUInt64((uint)region.Width, (uint)region.Height));
            outType.SetUINT64(MF_MT_FRAME_RATE, PackUInt64(Fps, 1));
            outType.SetUINT64(MF_MT_PIXEL_ASPECT_RATIO, PackUInt64(1, 1));
            Marshal.ThrowExceptionForHR(writer.AddStream(outType, out var streamIndex));

            Marshal.ThrowExceptionForHR(MFCreateMediaType(out inType));
            inType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
            inType.SetGUID(MF_MT_SUBTYPE, MFVideoFormat_RGB32);
            inType.SetUINT32(MF_MT_INTERLACE_MODE, 2);
            inType.SetUINT64(MF_MT_FRAME_SIZE, PackUInt64((uint)region.Width, (uint)region.Height));
            inType.SetUINT64(MF_MT_FRAME_RATE, PackUInt64(Fps, 1));
            inType.SetUINT64(MF_MT_PIXEL_ASPECT_RATIO, PackUInt64(1, 1));
            inType.SetUINT32(MF_MT_DEFAULT_STRIDE, (uint)(region.Width * 4));
            Marshal.ThrowExceptionForHR(writer.SetInputMediaType(streamIndex, inType, IntPtr.Zero));

            uint? audioStream = null;
            if ((audioOptions.Microphone || audioOptions.SystemSound) && !token.IsCancellationRequested)
            {
                audio = new RecordingAudio(audioOptions);
                if (audio.HasSources)
                    audioStream = AddAudioStream(writer);
            }
            Marshal.ThrowExceptionForHR(writer.BeginWriting());

            screenDc = GetDC(IntPtr.Zero);
            memDc = CreateCompatibleDC(screenDc);
            var bmi = new BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                Width = region.Width,
                Height = -region.Height, // top-down DIB
                Planes = 1,
                BitCount = 32,
                Compression = 0
            };
            dibBitmap = CreateDIBSection(memDc, ref bmi, 0, out var dibBits, IntPtr.Zero, 0);
            if (dibBitmap == IntPtr.Zero || dibBits == IntPtr.Zero)
                throw new InvalidOperationException("无法创建截屏位图缓冲区。");
            oldBitmap = SelectObject(memDc, dibBitmap);

            var frameBytes = (uint)(region.Width * region.Height * 4);
            var audioBuffer = audioStream.HasValue ? new short[1024 * RecordingAudio.Channels] : [];
            var origin = RecordingAudio.ClockNow();
            if (!token.IsCancellationRequested)
                audio?.Start();
            var frameIndex = 0L;
            var videoEnd = 0L;
            var wasLeftDown = false;
            var wasRightDown = false;
            var ripples = new List<(int X, int Y, long StartTick, bool IsRight)>(8);

            while (!token.IsCancellationRequested)
            {
                if (paused)
                {
                    var pauseStart = RecordingAudio.ClockNow();
                    while (paused && !token.IsCancellationRequested)
                    {
                        if (token.WaitHandle.WaitOne(40))
                            break;
                    }
                    var pauseDelta = RecordingAudio.ClockNow() - pauseStart;
                    origin += pauseDelta;
                    continue;
                }

                var targetTime = frameIndex * RecordingAudio.TicksPerSecond / Fps;
                var waitMs = (int)((targetTime - (RecordingAudio.ClockNow() - origin)) / TimeSpan.TicksPerMillisecond);
                if (waitMs > 1)
                {
                    if (token.WaitHandle.WaitOne(waitMs))
                        break;
                }

                BitBlt(memDc, 0, 0, region.Width, region.Height, screenDc, region.X, region.Y, SrcCopy | CaptureBlt);
                if (showClickRipple)
                    DrawClickRipples(memDc, region.X, region.Y, ripples, ref wasLeftDown, ref wasRightDown);
                DrawMouseCursor(memDc, region.X, region.Y);

                var sampleTime = RecordingAudio.ClockNow() - origin;
                WriteSample(writer, streamIndex, dibBits, frameBytes, sampleTime, FrameDuration100Ns);
                videoEnd = sampleTime + FrameDuration100Ns;
                if (audioStream is { } audioIndex)
                {
                    audio!.Drain(origin);
                    WriteAudioSamples(writer, audioIndex, audio, audioBuffer, sampleTime - RecordingAudio.ReadDelay);
                }
                frameIndex++;
            }

            if (audioStream is { } lastAudioIndex && videoEnd > 0)
            {
                audio!.Drain(origin);
                WriteAudioSamples(writer, lastAudioIndex, audio, audioBuffer,
                    Math.Min(videoEnd, RecordingAudio.ClockNow() - origin));
            }
            audio?.Dispose();
            var audioWarning = audio?.Warning;
            audio = null;

            Marshal.ThrowExceptionForHR(writer.Finalize());
            var saved = File.Exists(outputPath) && new FileInfo(outputPath).Length > 0;
            if (saved)
                succeeded = true;
            return new RecordingResult(saved ? outputPath : null, audioWarning);
        }
        finally
        {
            audio?.Dispose();
            if (oldBitmap != IntPtr.Zero && memDc != IntPtr.Zero)
                SelectObject(memDc, oldBitmap);
            if (dibBitmap != IntPtr.Zero)
                DeleteObject(dibBitmap);
            if (memDc != IntPtr.Zero)
                DeleteDC(memDc);
            if (screenDc != IntPtr.Zero)
                ReleaseDC(IntPtr.Zero, screenDc);

            ReleaseCom(inType);
            ReleaseCom(outType);
            ReleaseCom(writer);
            ReleaseCom(writerAttrs);
            if (mfStarted)
                MFShutdown();

            if (!succeeded && File.Exists(outputPath))
            {
                try { File.Delete(outputPath); }
                catch { }
            }
        }
    }

    private static uint AddAudioStream(IMFSinkWriter writer)
    {
        IMFMediaType? output = null;
        IMFMediaType? input = null;
        try
        {
            Marshal.ThrowExceptionForHR(MFCreateMediaType(out output));
            ConfigureAudioType(output, MFAudioFormat_AAC, 24_000);
            Marshal.ThrowExceptionForHR(writer.AddStream(output, out var streamIndex));

            Marshal.ThrowExceptionForHR(MFCreateMediaType(out input));
            ConfigureAudioType(input, MFAudioFormat_PCM, RecordingAudio.SampleRate * RecordingAudio.BytesPerFrame);
            Marshal.ThrowExceptionForHR(input.SetUINT32(MF_MT_AUDIO_BLOCK_ALIGNMENT, RecordingAudio.BytesPerFrame));
            Marshal.ThrowExceptionForHR(writer.SetInputMediaType(streamIndex, input, IntPtr.Zero));
            return streamIndex;
        }
        finally
        {
            ReleaseCom(input);
            ReleaseCom(output);
        }
    }

    private static void ConfigureAudioType(IMFMediaType mediaType, Guid subtype, uint bytesPerSecond)
    {
        Marshal.ThrowExceptionForHR(mediaType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio));
        Marshal.ThrowExceptionForHR(mediaType.SetGUID(MF_MT_SUBTYPE, subtype));
        Marshal.ThrowExceptionForHR(mediaType.SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, RecordingAudio.Channels));
        Marshal.ThrowExceptionForHR(mediaType.SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, RecordingAudio.SampleRate));
        Marshal.ThrowExceptionForHR(mediaType.SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, sizeof(short) * 8));
        Marshal.ThrowExceptionForHR(mediaType.SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, bytesPerSecond));
    }

    private static unsafe void WriteAudioSamples(IMFSinkWriter writer, uint streamIndex, RecordingAudio audio,
        short[] samples, long until)
    {
        fixed (short* data = samples)
        {
            int bytes;
            while ((bytes = audio.ReadMixed(until, samples, out var sampleTime, out var duration)) > 0)
                WriteSample(writer, streamIndex, (IntPtr)data, (uint)bytes, sampleTime, duration);
        }
    }

    private static void WriteSample(IMFSinkWriter writer, uint streamIndex, IntPtr srcBits,
        uint byteLength, long sampleTime, long duration)
    {
        IMFMediaBuffer? buffer = null;
        IMFSample? sample = null;
        try
        {
            Marshal.ThrowExceptionForHR(MFCreateMemoryBuffer(byteLength, out buffer));
            Marshal.ThrowExceptionForHR(buffer.Lock(out var destPtr, out _, out _));
            try
            {
                unsafe { Buffer.MemoryCopy(srcBits.ToPointer(), destPtr.ToPointer(), byteLength, byteLength); }
            }
            finally
            {
                buffer.Unlock();
            }
            Marshal.ThrowExceptionForHR(buffer.SetCurrentLength(byteLength));
            Marshal.ThrowExceptionForHR(MFCreateSample(out sample));
            Marshal.ThrowExceptionForHR(sample.AddBuffer(buffer));
            Marshal.ThrowExceptionForHR(sample.SetSampleTime(sampleTime));
            Marshal.ThrowExceptionForHR(sample.SetSampleDuration(duration));
            Marshal.ThrowExceptionForHR(writer.WriteSample(streamIndex, sample));
        }
        finally
        {
            ReleaseCom(sample);
            ReleaseCom(buffer);
        }
    }

    private static void DrawClickRipples(
        IntPtr destDc,
        int originX,
        int originY,
        List<(int X, int Y, long StartTick, bool IsRight)> ripples,
        ref bool wasLeftDown,
        ref bool wasRightDown)
    {
        var now = Environment.TickCount64;
        var leftDown = (GetAsyncKeyState(0x01) & 0x8000) != 0;
        var rightDown = (GetAsyncKeyState(0x02) & 0x8000) != 0;

        if ((leftDown && !wasLeftDown) || (rightDown && !wasRightDown))
        {
            var ci = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
            if (GetCursorInfo(ref ci))
                ripples.Add((ci.ScreenPos.X - originX, ci.ScreenPos.Y - originY, now, rightDown && !wasRightDown));
        }
        wasLeftDown = leftDown;
        wasRightDown = rightDown;

        const long durationMs = 360;
        for (var i = ripples.Count - 1; i >= 0; i--)
        {
            var age = now - ripples[i].StartTick;
            if (age < 0 || age > durationMs)
            {
                ripples.RemoveAt(i);
                continue;
            }
            var progress = age / (double)durationMs;
            var radius = (int)Math.Round(6 + progress * 22);
            var color = ripples[i].IsRight ? 0x00F59E0Bu : 0x004444EFu; // BGR: 右键琥珀黄 / 左键珊瑚红
            var pen = CreatePen(0, progress < 0.5 ? 3 : 2, color);
            var nullBrush = GetStockObject(5); // NULL_BRUSH
            var oldPen = SelectObject(destDc, pen);
            var oldBrush = SelectObject(destDc, nullBrush);
            Ellipse(destDc, ripples[i].X - radius, ripples[i].Y - radius, ripples[i].X + radius, ripples[i].Y + radius);
            SelectObject(destDc, oldPen);
            SelectObject(destDc, oldBrush);
            DeleteObject(pen);
        }
    }

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("gdi32.dll")] private static extern IntPtr CreatePen(int fnPenStyle, int nWidth, uint crColor);
    [DllImport("gdi32.dll")] private static extern IntPtr GetStockObject(int fnObject);
    [DllImport("gdi32.dll")] private static extern bool Ellipse(IntPtr hdc, int left, int top, int right, int bottom);

    private static void DrawMouseCursor(IntPtr destDc, int originX, int originY)
    {
        var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref info) || (info.Flags & 1) == 0 || info.Cursor == IntPtr.Zero)
            return;
        var x = info.ScreenPos.X - originX;
        var y = info.ScreenPos.Y - originY;
        if (GetIconInfo(info.Cursor, out var iconInfo))
        {
            x -= iconInfo.XHotspot;
            y -= iconInfo.YHotspot;
            if (iconInfo.MaskBitmap != IntPtr.Zero) DeleteObject(iconInfo.MaskBitmap);
            if (iconInfo.ColorBitmap != IntPtr.Zero) DeleteObject(iconInfo.ColorBitmap);
        }
        DrawIconEx(destDc, x, y, info.Cursor, 0, 0, 0, IntPtr.Zero, 0x0003);
    }

    private static ulong PackUInt64(uint hi, uint lo) => ((ulong)hi << 32) | lo;

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
            Marshal.ReleaseComObject(obj);
    }

    private const uint SrcCopy = 0x00CC0020;
    private const uint CaptureBlt = 0x40000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int Size;
        public int Flags;
        public IntPtr Cursor;
        public NativePoint ScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public bool IsIcon;
        public int XHotspot;
        public int YHotspot;
        public IntPtr MaskBitmap;
        public IntPtr ColorBitmap;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfoHeader pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int w, int h, IntPtr hdcSrc, int xSrc, int ySrc, uint rop);
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo pci);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr hIcon, out IconInfo piconinfo);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon, int cxWidth, int cyWidth, uint istepIfAniCur, IntPtr hbrFlickerFreeDraw, uint diFlags);

    [DllImport("mfplat.dll", ExactSpelling = true)] private static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll", ExactSpelling = true)] private static extern int MFShutdown();
    [DllImport("mfplat.dll", ExactSpelling = true)] private static extern int MFCreateAttributes(out IMFAttributes attributes, uint initialSize);
    [DllImport("mfplat.dll", ExactSpelling = true)] private static extern int MFCreateMediaType(out IMFMediaType mediaType);
    [DllImport("mfplat.dll", ExactSpelling = true)] private static extern int MFCreateMemoryBuffer(uint maxLength, out IMFMediaBuffer buffer);
    [DllImport("mfplat.dll", ExactSpelling = true)] private static extern int MFCreateSample(out IMFSample sample);
    [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MFCreateSinkWriterFromURL(string outputUrl, IntPtr byteStream, IMFAttributes? attributes, out IMFSinkWriter sinkWriter);

    [ComImport, Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFAttributes
    {
        [PreserveSig] int GetItem();
        [PreserveSig] int GetItemType();
        [PreserveSig] int CompareItem();
        [PreserveSig] int Compare();
        [PreserveSig] int GetUINT32();
        [PreserveSig] int GetUINT64();
        [PreserveSig] int GetDouble();
        [PreserveSig] int GetGUID();
        [PreserveSig] int GetStringLength();
        [PreserveSig] int GetString();
        [PreserveSig] int GetAllocatedString();
        [PreserveSig] int GetBlobSize();
        [PreserveSig] int GetBlob();
        [PreserveSig] int GetAllocatedBlob();
        [PreserveSig] int GetUnknown();
        [PreserveSig] int SetItem();
        [PreserveSig] int DeleteItem();
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid guidKey, uint value);
        [PreserveSig] int SetUINT64(in Guid guidKey, ulong value);
        [PreserveSig] int SetDouble();
        [PreserveSig] int SetGUID(in Guid guidKey, in Guid value);
        [PreserveSig] int SetString();
        [PreserveSig] int SetBlob();
        [PreserveSig] int SetUnknown();
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount();
        [PreserveSig] int GetItemByIndex();
        [PreserveSig] int CopyAllItems();
    }

    [ComImport, Guid("44AE0FA8-EA31-4109-8D2E-4CAE4997C555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaType : IMFAttributes
    {
        [PreserveSig] new int GetItem();
        [PreserveSig] new int GetItemType();
        [PreserveSig] new int CompareItem();
        [PreserveSig] new int Compare();
        [PreserveSig] new int GetUINT32();
        [PreserveSig] new int GetUINT64();
        [PreserveSig] new int GetDouble();
        [PreserveSig] new int GetGUID();
        [PreserveSig] new int GetStringLength();
        [PreserveSig] new int GetString();
        [PreserveSig] new int GetAllocatedString();
        [PreserveSig] new int GetBlobSize();
        [PreserveSig] new int GetBlob();
        [PreserveSig] new int GetAllocatedBlob();
        [PreserveSig] new int GetUnknown();
        [PreserveSig] new int SetItem();
        [PreserveSig] new int DeleteItem();
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32(in Guid guidKey, uint value);
        [PreserveSig] new int SetUINT64(in Guid guidKey, ulong value);
        [PreserveSig] new int SetDouble();
        [PreserveSig] new int SetGUID(in Guid guidKey, in Guid value);
        [PreserveSig] new int SetString();
        [PreserveSig] new int SetBlob();
        [PreserveSig] new int SetUnknown();
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount();
        [PreserveSig] new int GetItemByIndex();
        [PreserveSig] new int CopyAllItems();
        [PreserveSig] int GetMajorType();
        [PreserveSig] int IsCompressedFormat();
        [PreserveSig] int IsEqual();
        [PreserveSig] int GetRepresentation();
        [PreserveSig] int FreeRepresentation();
    }

    [ComImport, Guid("045FA593-8799-42B8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
        [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport, Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSample : IMFAttributes
    {
        [PreserveSig] new int GetItem();
        [PreserveSig] new int GetItemType();
        [PreserveSig] new int CompareItem();
        [PreserveSig] new int Compare();
        [PreserveSig] new int GetUINT32();
        [PreserveSig] new int GetUINT64();
        [PreserveSig] new int GetDouble();
        [PreserveSig] new int GetGUID();
        [PreserveSig] new int GetStringLength();
        [PreserveSig] new int GetString();
        [PreserveSig] new int GetAllocatedString();
        [PreserveSig] new int GetBlobSize();
        [PreserveSig] new int GetBlob();
        [PreserveSig] new int GetAllocatedBlob();
        [PreserveSig] new int GetUnknown();
        [PreserveSig] new int SetItem();
        [PreserveSig] new int DeleteItem();
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32(in Guid guidKey, uint value);
        [PreserveSig] new int SetUINT64(in Guid guidKey, ulong value);
        [PreserveSig] new int SetDouble();
        [PreserveSig] new int SetGUID(in Guid guidKey, in Guid value);
        [PreserveSig] new int SetString();
        [PreserveSig] new int SetBlob();
        [PreserveSig] new int SetUnknown();
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount();
        [PreserveSig] new int GetItemByIndex();
        [PreserveSig] new int CopyAllItems();
        [PreserveSig] int GetSampleFlags();
        [PreserveSig] int SetSampleFlags();
        [PreserveSig] int GetSampleTime();
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        [PreserveSig] int GetSampleDuration();
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        [PreserveSig] int GetBufferCount();
        [PreserveSig] int GetBufferByIndex();
        [PreserveSig] int ConvertToContiguousBuffer();
        [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport, Guid("3137F1CD-FE5E-4805-A5D8-FB477448CB3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSinkWriter
    {
        [PreserveSig] int AddStream(IMFMediaType pTargetMediaType, out uint pdwStreamIndex);
        [PreserveSig] int SetInputMediaType(uint dwStreamIndex, IMFMediaType pInputMediaType, IntPtr pEncodingParameters);
        [PreserveSig] int BeginWriting();
        [PreserveSig] int WriteSample(uint dwStreamIndex, IMFSample pSample);
        [PreserveSig] int SendStreamTick(uint dwStreamIndex, long llTimestamp);
        [PreserveSig] int PlaceMarker(int eMarkerType, uint dwStreamIndex, IntPtr pvContext);
        [PreserveSig] int NotifyEndOfSegment(uint dwStreamIndex);
        [PreserveSig] int Flush(uint dwStreamIndex);
        [PreserveSig] int Finalize();
    }
}
