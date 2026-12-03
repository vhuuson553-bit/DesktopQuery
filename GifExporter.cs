using System.IO;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace DesktopSearch;

internal enum RecordingExportFormat
{
    Mp4,
    Gif,
    Both
}

// 零外部依赖高清 GIF 动图导出器：
// - 使用 Windows 原生 Media Foundation (IMFSourceReader) 解码 MP4 为 RGB32 帧
// - 使用 SkiaSharp 高质量等比缩放 + Median-Cut 256 色自适应调色板 + 5-5-5 LUT 极速映射 + 标准 GIF89a LZW 无限循环编码
internal static class GifExporter
{
    private const uint MfVersion = 0x00020070;
    private const uint MfStartupNoSocket = 1;
    private const uint FirstVideoStream = 0xFFFFFFFC; // MF_SOURCE_READER_FIRST_VIDEO_STREAM
    private const uint StreamFlagEndOfStream = 0x00000002;
    private const uint StreamFlagCurrentMediaTypeChanged = 0x00000010;
    private const int MaxGifFrames = 320;

    private static readonly Guid MF_MT_MAJOR_TYPE = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
    private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid MF_MT_SUBTYPE = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
    private static readonly Guid MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00AA00389B71");
    private static readonly Guid MF_MT_FRAME_SIZE = new("1652C33D-D6B2-4012-B834-72030849A37D");
    private static readonly Guid MF_MT_DEFAULT_STRIDE = new("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");
    private static readonly Guid MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING = new("FB394F3D-CCF1-42EE-BBB3-F9B845D5681D");

    public static Task<(bool Success, string? Error)> ExportMp4ToGifAsync(
        string mp4Path,
        string gifPath,
        int maxWidth = 860,
        int targetFps = 12,
        CancellationToken ct = default)
    {
        return Task.Run(() => ExportMp4ToGifCore(mp4Path, gifPath, maxWidth, targetFps, ct), ct);
    }

    private static (bool Success, string? Error) ExportMp4ToGifCore(
        string mp4Path,
        string gifPath,
        int maxWidth,
        int targetFps,
        CancellationToken ct)
    {
        var mfStarted = false;
        IMFAttributes? attrs = null;
        IMFSourceReader? reader = null;
        IMFMediaType? reqType = null;
        IMFMediaType? actualType = null;

        try
        {
            if (!File.Exists(mp4Path))
                return (false, "源视频文件不存在。");

            Marshal.ThrowExceptionForHR(MFStartup(MfVersion, MfStartupNoSocket));
            mfStarted = true;

            Marshal.ThrowExceptionForHR(MFCreateAttributes(out attrs, 1));
            attrs.SetUINT32(MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING, 1);

            Marshal.ThrowExceptionForHR(MFCreateSourceReaderFromURL(mp4Path, attrs, out reader));

            Marshal.ThrowExceptionForHR(MFCreateMediaType(out reqType));
            reqType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
            reqType.SetGUID(MF_MT_SUBTYPE, MFVideoFormat_RGB32);
            Marshal.ThrowExceptionForHR(reader.SetCurrentMediaType(FirstVideoStream, IntPtr.Zero, reqType));

            Marshal.ThrowExceptionForHR(reader.GetCurrentMediaType(FirstVideoStream, out actualType));
            Marshal.ThrowExceptionForHR(actualType.GetUINT64(MF_MT_FRAME_SIZE, out var packedSize));
            var srcW = (int)(packedSize >> 32);
            var srcH = (int)(packedSize & 0xFFFFFFFF);
            if (srcW <= 0 || srcH <= 0)
                return (false, "无法读取视频分辨率。");

            var decodedW = srcW;
            var decodedH = srcH;
            int defaultStride = srcW * 4;
            if (actualType.GetUINT32(MF_MT_DEFAULT_STRIDE, out var rawStride) == 0)
                defaultStride = unchecked((int)rawStride);
            var isBottomUp = defaultStride < 0;
            var absStride = Math.Max(srcW * 4, Math.Abs(defaultStride));

            var scale = srcW > maxWidth ? maxWidth / (double)srcW : 1.0;
            var dstW = Math.Max(16, (int)Math.Round(srcW * scale));
            var dstH = Math.Max(16, (int)Math.Round(srcH * scale));

            var fps = Math.Clamp(targetFps, 6, 18);
            var minIntervalHns = 10_000_000L / fps;
            var delayCentiseconds = (ushort)Math.Clamp((int)Math.Round(100.0 / fps), 5, 20);

            var frames = new List<byte[]>();
            long lastCapturedTs = long.MinValue;
            var rowBuffer = new byte[srcW * srcH * 4];

            while (!ct.IsCancellationRequested && frames.Count < MaxGifFrames)
            {
                var hr = reader.ReadSample(FirstVideoStream, 0, out _, out var flags, out var timestamp, out var sample);
                if (hr < 0)
                    break;
                try
                {
                    if ((flags & StreamFlagEndOfStream) != 0)
                        break;
                    if ((flags & StreamFlagCurrentMediaTypeChanged) != 0)
                    {
                        if (reader.GetCurrentMediaType(FirstVideoStream, out var changedType) == 0 && changedType is not null)
                        {
                            try
                            {
                                if (changedType.GetUINT64(MF_MT_FRAME_SIZE, out var newSize) == 0)
                                {
                                    var nw = (int)(newSize >> 32);
                                    var nh = (int)(newSize & 0xFFFFFFFF);
                                    if (nw >= srcW && nh >= srcH)
                                    {
                                        decodedW = nw;
                                        decodedH = nh;
                                        absStride = Math.Max(absStride, decodedW * 4);
                                    }
                                }
                                if (changedType.GetUINT32(MF_MT_DEFAULT_STRIDE, out var newStride) == 0)
                                {
                                    defaultStride = unchecked((int)newStride);
                                    isBottomUp = defaultStride < 0;
                                    absStride = Math.Max(decodedW * 4, Math.Abs(defaultStride));
                                }
                            }
                            finally
                            {
                                Marshal.ReleaseComObject(changedType);
                            }
                        }
                    }
                    if (sample is null)
                        continue;
                    if (lastCapturedTs != long.MinValue && timestamp - lastCapturedTs < minIntervalHns)
                        continue;

                    IMFMediaBuffer? buffer = null;
                    if (sample.GetBufferByIndex(0, out buffer) < 0 || buffer is null)
                    {
                        if (sample.ConvertToContiguousBuffer(out buffer) < 0 || buffer is null)
                            continue;
                    }
                    try
                    {
                        var dstRowBytes = srcW * 4;
                        var copied = false;

                        // 优先使用 IMF2DBuffer.Lock2D 获取精确的硬件/解码器行跨距(lPitch)与首行指针(scanline0)
                        if (buffer is IMF2DBuffer buffer2D &&
                            buffer2D.Lock2D(out var scanline0, out var pitch) == 0 &&
                            scanline0 != IntPtr.Zero &&
                            Math.Abs(pitch) >= dstRowBytes)
                        {
                            try
                            {
                                for (var y = 0; y < srcH; y++)
                                {
                                    var rowPtr = IntPtr.Add(scanline0, y * pitch);
                                    Marshal.Copy(rowPtr, rowBuffer, y * dstRowBytes, dstRowBytes);
                                }
                                copied = true;
                            }
                            finally
                            {
                                buffer2D.Unlock2D();
                            }
                        }
                        else if (buffer.Lock(out var ptr, out _, out var curLen) == 0 && ptr != IntPtr.Zero && curLen > 0)
                        {
                            try
                            {
                                // H.264 解码器对非 16px 对齐的裁剪宽度（如 734x380 -> 736x384）会按宏块对齐输出行宽
                                var effectiveStride = Math.Max(absStride, decodedW * 4);
                                var aligned16W = (srcW + 15) & ~15;
                                var aligned16H = (srcH + 15) & ~15;
                                if (curLen == (uint)(aligned16W * aligned16H * 4))
                                    effectiveStride = Math.Max(effectiveStride, aligned16W * 4);
                                else if (curLen == (uint)(decodedW * decodedH * 4))
                                    effectiveStride = Math.Max(effectiveStride, decodedW * 4);
                                else if (curLen > (uint)(srcW * srcH * 4) && curLen % (uint)srcH == 0)
                                    effectiveStride = Math.Max(effectiveStride, (int)(curLen / (uint)srcH));

                                var totalBufferRows = (int)(curLen / (uint)effectiveStride);
                                var maxRows = Math.Min(srcH, totalBufferRows);
                                for (var y = 0; y < maxRows; y++)
                                {
                                    var srcY = isBottomUp ? (totalBufferRows - 1 - y) : y;
                                    Marshal.Copy(IntPtr.Add(ptr, srcY * effectiveStride), rowBuffer, y * dstRowBytes, dstRowBytes);
                                }
                                copied = maxRows > 0;
                            }
                            finally
                            {
                                buffer.Unlock();
                            }
                        }

                        if (!copied)
                            continue;

                        // Media Foundation MFVideoFormat_RGB32 的第 4 字节（Alpha）恒为 0x00；
                        // 必须先将所有像素 Alpha 置为 0xFF，否则 SkiaSharp 立方插值缩放时会按透明黑(0)乘算导致整帧变全黑！
                        for (var p = 3; p < rowBuffer.Length; p += 4)
                            rowBuffer[p] = 255;

                        var frameBgra = ResizeBgra(rowBuffer, srcW, srcH, dstW, dstH);
                        frames.Add(frameBgra);
                        lastCapturedTs = timestamp;
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(buffer);
                    }
                }
                finally
                {
                    if (sample is not null)
                        Marshal.ReleaseComObject(sample);
                }
            }

            if (ct.IsCancellationRequested)
                return (false, "已取消导出 GIF。");
            if (frames.Count == 0)
                return (false, "视频中没有可导出的画面帧。");

            var palette = BuildMedianCutPalette(frames, dstW, dstH);
            var lut = BuildRgb555Lookup(palette);

            var tempPath = gifPath + ".tmp";
            try
            {
                WriteGif89a(tempPath, dstW, dstH, palette, lut, frames, delayCentiseconds, ct);
                File.Move(tempPath, gifPath, overwrite: true);
                return (true, null);
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw;
            }
        }
        catch (OperationCanceledException)
        {
            return (false, "已取消导出 GIF。");
        }
        catch (Exception error)
        {
            return (false, $"导出 GIF 失败：{error.Message}");
        }
        finally
        {
            if (actualType is not null) Marshal.ReleaseComObject(actualType);
            if (reqType is not null) Marshal.ReleaseComObject(reqType);
            if (reader is not null) Marshal.ReleaseComObject(reader);
            if (attrs is not null) Marshal.ReleaseComObject(attrs);
            if (mfStarted) MFShutdown();
        }
    }

    private static byte[] ResizeBgra(byte[] src, int srcW, int srcH, int dstW, int dstH)
    {
        if (srcW == dstW && srcH == dstH)
            return (byte[])src.Clone();

        var srcInfo = new SKImageInfo(srcW, srcH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bmp = new SKBitmap(srcInfo);
        Marshal.Copy(src, 0, bmp.GetPixels(), src.Length);
        using var resized = bmp.Resize(
            new SKImageInfo(dstW, dstH, SKColorType.Bgra8888, SKAlphaType.Premul),
            new SKSamplingOptions(SKCubicResampler.CatmullRom));
        if (resized is null)
            return (byte[])src.Clone();

        var output = new byte[dstW * dstH * 4];
        Marshal.Copy(resized.GetPixels(), output, 0, output.Length);
        return output;
    }

    private readonly record struct RgbColor(byte R, byte G, byte B);

    private static RgbColor[] BuildMedianCutPalette(List<byte[]> frames, int w, int h)
    {
        // 从多帧均匀采样约 24,000 个代表像素，做 Median-Cut 生成高保真 256 色全局调色板
        var samples = new List<RgbColor>(26000);
        var frameStep = Math.Max(1, frames.Count / 16);
        var pixelCount = w * h;
        var pixelStep = Math.Max(1, pixelCount / 1600);

        for (var f = 0; f < frames.Count; f += frameStep)
        {
            var data = frames[f];
            for (var p = 0; p < pixelCount; p += pixelStep)
            {
                var off = p * 4;
                samples.Add(new RgbColor(data[off + 2], data[off + 1], data[off]));
            }
        }

        if (samples.Count == 0)
            samples.Add(new RgbColor(0, 0, 0));

        var boxes = new List<List<RgbColor>>(256) { samples };
        while (boxes.Count < 256)
        {
            var splitIdx = -1;
            var bestRange = -1;
            for (var i = 0; i < boxes.Count; i++)
            {
                var box = boxes[i];
                if (box.Count <= 1) continue;
                var range = MaxChannelRange(box, out _);
                if (range > bestRange)
                {
                    bestRange = range;
                    splitIdx = i;
                }
            }
            if (splitIdx < 0 || bestRange <= 1)
                break;

            var target = boxes[splitIdx];
            MaxChannelRange(target, out var channel);
            target.Sort((a, b) => channel switch
            {
                0 => a.R.CompareTo(b.R),
                1 => a.G.CompareTo(b.G),
                _ => a.B.CompareTo(b.B)
            });

            var mid = target.Count / 2;
            var left = target.GetRange(0, mid);
            var right = target.GetRange(mid, target.Count - mid);
            boxes[splitIdx] = left;
            boxes.Add(right);
        }

        var palette = new RgbColor[256];
        for (var i = 0; i < boxes.Count && i < 256; i++)
        {
            var box = boxes[i];
            long sr = 0, sg = 0, sb = 0;
            foreach (var c in box) { sr += c.R; sg += c.G; sb += c.B; }
            var cnt = Math.Max(1, box.Count);
            palette[i] = new RgbColor((byte)(sr / cnt), (byte)(sg / cnt), (byte)(sb / cnt));
        }
        return palette;
    }

    private static int MaxChannelRange(List<RgbColor> box, out int channel)
    {
        byte minR = 255, maxR = 0, minG = 255, maxG = 0, minB = 255, maxB = 0;
        foreach (var c in box)
        {
            if (c.R < minR) minR = c.R; if (c.R > maxR) maxR = c.R;
            if (c.G < minG) minG = c.G; if (c.G > maxG) maxG = c.G;
            if (c.B < minB) minB = c.B; if (c.B > maxB) maxB = c.B;
        }
        var dr = maxR - minR;
        var dg = maxG - minG;
        var db = maxB - minB;
        if (dg >= dr && dg >= db) { channel = 1; return dg; }
        if (dr >= dg && dr >= db) { channel = 0; return dr; }
        channel = 2;
        return db;
    }

    private static byte[] BuildRgb555Lookup(RgbColor[] palette)
    {
        var lut = new byte[32 * 32 * 32];
        for (var r5 = 0; r5 < 32; r5++)
        {
            var r = (r5 << 3) | (r5 >> 2);
            for (var g5 = 0; g5 < 32; g5++)
            {
                var g = (g5 << 3) | (g5 >> 2);
                for (var b5 = 0; b5 < 32; b5++)
                {
                    var b = (b5 << 3) | (b5 >> 2);
                    var bestIdx = 0;
                    var bestDist = int.MaxValue;
                    for (var i = 0; i < palette.Length; i++)
                    {
                        var dr = r - palette[i].R;
                        var dg = g - palette[i].G;
                        var db = b - palette[i].B;
                        var dist = dr * dr * 3 + dg * dg * 4 + db * db * 2;
                        if (dist < bestDist)
                        {
                            bestDist = dist;
                            bestIdx = i;
                            if (dist == 0) break;
                        }
                    }
                    lut[(r5 << 10) | (g5 << 5) | b5] = (byte)bestIdx;
                }
            }
        }
        return lut;
    }

    private static void WriteGif89a(
        string path,
        int width,
        int height,
        RgbColor[] palette,
        byte[] rgb555Lut,
        List<byte[]> frames,
        ushort delayCs,
        CancellationToken ct)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        using var bw = new BinaryWriter(fs);

        // Header + Logical Screen Descriptor
        bw.Write("GIF89a"u8);
        bw.Write((ushort)width);
        bw.Write((ushort)height);
        bw.Write((byte)0xF7); // Global Color Table flag=1, ColorRes=7, Sort=0, Size=7 (256 colors)
        bw.Write((byte)0);    // Background Color Index
        bw.Write((byte)0);    // Pixel Aspect Ratio

        // Global Color Table (256 * 3 bytes)
        for (var i = 0; i < 256; i++)
        {
            bw.Write(palette[i].R);
            bw.Write(palette[i].G);
            bw.Write(palette[i].B);
        }

        // NETSCAPE2.0 Application Extension (无限循环播放)
        bw.Write((byte)0x21);
        bw.Write((byte)0xFF);
        bw.Write((byte)11);
        bw.Write("NETSCAPE2.0"u8);
        bw.Write((byte)3);
        bw.Write((byte)1);
        bw.Write((ushort)0); // 0 = loop forever
        bw.Write((byte)0);

        var indexed = new byte[width * height];
        for (var f = 0; f < frames.Count; f++)
        {
            ct.ThrowIfCancellationRequested();
            var bgra = frames[f];
            for (var p = 0; p < indexed.Length; p++)
            {
                var off = p * 4;
                var key = ((bgra[off + 2] >> 3) << 10) | ((bgra[off + 1] >> 3) << 5) | (bgra[off] >> 3);
                indexed[p] = rgb555Lut[key];
            }

            // Graphic Control Extension
            bw.Write((byte)0x21);
            bw.Write((byte)0xF9);
            bw.Write((byte)4);
            bw.Write((byte)0x04); // Disposal = Do not dispose
            bw.Write(delayCs);
            bw.Write((byte)0);    // Transparent color index (unused)
            bw.Write((byte)0);

            // Image Descriptor
            bw.Write((byte)0x2C);
            bw.Write((ushort)0);
            bw.Write((ushort)0);
            bw.Write((ushort)width);
            bw.Write((ushort)height);
            bw.Write((byte)0);

            WriteLzwCompressedData(bw, indexed, minCodeSize: 8);
        }

        bw.Write((byte)0x3B); // GIF Trailer
    }

    private static void WriteLzwCompressedData(BinaryWriter bw, byte[] indices, int minCodeSize)
    {
        bw.Write((byte)minCodeSize);
        var clearCode = 1 << minCodeSize;
        var eoiCode = clearCode + 1;

        var subBlock = new byte[255];
        var subLen = 0;
        var bitBuf = 0;
        var bitCount = 0;

        void EmitBits(int code, int codeSize)
        {
            bitBuf |= code << bitCount;
            bitCount += codeSize;
            while (bitCount >= 8)
            {
                subBlock[subLen++] = (byte)(bitBuf & 0xFF);
                bitBuf >>= 8;
                bitCount -= 8;
                if (subLen == 255)
                {
                    bw.Write((byte)255);
                    bw.Write(subBlock, 0, 255);
                    subLen = 0;
                }
            }
        }

        const int hashSize = 5003;
        var hashKeys = new int[hashSize];
        var hashVals = new int[hashSize];
        Array.Fill(hashKeys, -1);

        var nextCode = eoiCode + 1;
        var codeSize = minCodeSize + 1;
        var maxCode = 1 << codeSize;

        EmitBits(clearCode, codeSize);
        if (indices.Length > 0)
        {
            var prefix = (int)indices[0];
            for (var i = 1; i < indices.Length; i++)
            {
                var k = (int)indices[i];
                var key = (prefix << 8) | k;
                var slot = (key * 2654435761u) % hashSize;
                var found = -1;
                while (hashKeys[slot] != -1)
                {
                    if (hashKeys[slot] == key)
                    {
                        found = hashVals[slot];
                        break;
                    }
                    slot = (slot + 1) % hashSize;
                }

                if (found >= 0)
                {
                    prefix = found;
                }
                else
                {
                    EmitBits(prefix, codeSize);
                    if (nextCode < 4096)
                    {
                        hashKeys[slot] = key;
                        hashVals[slot] = nextCode++;
                        if (nextCode > maxCode && codeSize < 12)
                        {
                            codeSize++;
                            maxCode = 1 << codeSize;
                        }
                    }
                    else
                    {
                        EmitBits(clearCode, codeSize);
                        Array.Fill(hashKeys, -1);
                        nextCode = eoiCode + 1;
                        codeSize = minCodeSize + 1;
                        maxCode = 1 << codeSize;
                    }
                    prefix = k;
                }
            }
            EmitBits(prefix, codeSize);
        }

        EmitBits(eoiCode, codeSize);
        if (bitCount > 0)
            subBlock[subLen++] = (byte)(bitBuf & 0xFF);
        if (subLen > 0)
        {
            bw.Write((byte)subLen);
            bw.Write(subBlock, 0, subLen);
        }
        bw.Write((byte)0); // Block terminator
    }

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(uint version, uint dwFlags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateAttributes(out IMFAttributes ppMFAttributes, uint cInitialSize);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MFCreateSourceReaderFromURL(string pwszURL, IMFAttributes? pAttributes, out IMFSourceReader ppSourceReader);

    [ComImport, Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFAttributes
    {
        [PreserveSig] int GetItem();
        [PreserveSig] int GetItemType();
        [PreserveSig] int CompareItem();
        [PreserveSig] int Compare();
        [PreserveSig] int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(in Guid guidKey, out ulong punValue);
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
        [PreserveSig] new int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] new int GetUINT64(in Guid guidKey, out ulong punValue);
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

    [ComImport, Guid("7DC9D5F9-9ED9-44EC-9BBF-0600BB589FBB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMF2DBuffer
    {
        [PreserveSig] int Lock2D(out IntPtr ppbScanline0, out int plPitch);
        [PreserveSig] int Unlock2D();
        [PreserveSig] int GetScanline0AndPitch(out IntPtr pbScanline0, out int plPitch);
        [PreserveSig] int IsContiguousFormat(out bool pfIsContiguous);
        [PreserveSig] int GetContiguousLength(out uint pcbLength);
        [PreserveSig] int ContiguousCopyTo(IntPtr pbDestBuffer, uint cbDestBuffer);
        [PreserveSig] int ContiguousCopyFrom(IntPtr pbSrcBuffer, uint cbSrcBuffer);
    }

    [ComImport, Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSample : IMFAttributes
    {
        [PreserveSig] new int GetItem();
        [PreserveSig] new int GetItemType();
        [PreserveSig] new int CompareItem();
        [PreserveSig] new int Compare();
        [PreserveSig] new int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] new int GetUINT64(in Guid guidKey, out ulong punValue);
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
        [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
        [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
        [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport, Guid("70AE66F2-C809-4E4F-8915-BDCB406B7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSourceReader
    {
        [PreserveSig] int GetStreamSelection(uint dwStreamIndex, out bool pfSelected);
        [PreserveSig] int SetStreamSelection(uint dwStreamIndex, bool fSelected);
        [PreserveSig] int GetNativeMediaType(uint dwStreamIndex, uint dwMediaTypeIndex, out IMFMediaType ppMediaType);
        [PreserveSig] int GetCurrentMediaType(uint dwStreamIndex, out IMFMediaType ppMediaType);
        [PreserveSig] int SetCurrentMediaType(uint dwStreamIndex, IntPtr pdwReserved, IMFMediaType pMediaType);
        [PreserveSig] int SetCurrentPosition(in Guid guidTimeFormat, IntPtr varPosition);
        [PreserveSig] int ReadSample(uint dwStreamIndex, uint dwControlFlags, out uint pdwActualStreamIndex,
            out uint pdwStreamFlags, out long pllTimestamp, out IMFSample? ppSample);
    }
}
