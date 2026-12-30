using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using MultiCopy.Native;
using MultiCopy.State;

namespace MultiCopy.Services;

/// <summary>
/// 纯 Win32 剪贴板读写封装。
/// 写操作会前置 <see cref="AppState.IsWritingClipboard"/> 以防自身回环。
/// 所有 Win32 调用（OpenClipboard / SetClipboardData 等）须在 UI 线程执行
/// （与监听器/钩子同线程，避免剪贴板锁竞争与回环标志竞态）；
/// 但图片编码本身已抽到 <see cref="ImageEncoding"/>，可由后台线程预执行
/// （见 <see cref="ImageEncodeCache"/>），与此约定不冲突。
/// </summary>
public sealed class ClipboardService
{
    private readonly AppState _state = AppState.Instance;

    /// <summary>
    /// 同步写入纯文本到剪贴板，含重试与超时（默认 200ms，远低于低级钩子 300ms 限制）。
    /// 成功返回 true 且系统接管 hGlobal（勿 Free）；超时返回 false。
    /// </summary>
    public bool SetClipboardTextSync(string text, int timeoutMs = 200)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (!Win32.OpenClipboard(IntPtr.Zero))
            {
                Thread.Sleep(5);
                continue;
            }

            try
            {
                // 防回环：EmptyClipboard 成功后必触发 WM_CLIPBOARDUPDATE，置位让
                // ClipboardListenerService.WndProc 收到时丢弃该事件（由其清位）。
                // 必须在 EmptyClipboard 成功后才置位——失败时不产生 WM_CLIPBOARDUPDATE，
                // 标志将永远无法被清位，下一次真实剪贴板事件会被误判为自身回环而丢弃。
                if (!Win32.EmptyClipboard())
                    return false;
                _state.IsWritingClipboard = true;

                int byteCount = (text.Length + 1) * 2; // Unicode + 终止符
                IntPtr hGlobal = Win32.GlobalAlloc(Constants.GMEM_MOVEABLE, (IntPtr)byteCount);
                if (hGlobal == IntPtr.Zero)
                    return false;

                IntPtr ptr = Win32.GlobalLock(hGlobal);
                if (ptr == IntPtr.Zero)
                {
                    Win32.GlobalFree(hGlobal);
                    return false;
                }

                Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
                // 写入 UTF-16 终止符
                Marshal.WriteInt16(ptr, text.Length * 2, 0);
                Win32.GlobalUnlock(hGlobal);

                IntPtr result = Win32.SetClipboardData(Constants.CF_UNICODETEXT, hGlobal);
                if (result == IntPtr.Zero)
                {
                    // 写入失败，自己释放内存
                    Win32.GlobalFree(hGlobal);
                    return false;
                }
                // 成功：系统接管 hGlobal，不要 Free
                return true;
            }
            finally
            {
                Win32.CloseClipboard();
            }
        }
        return false;
    }

    /// <summary>
    /// 读取剪贴板纯文本（CF_UNICODETEXT）。无可读文本返回 null。
    /// 不修改剪贴板，不触发防回环标志。
    /// </summary>
    public string? GetClipboardText()
    {
        if (!Win32.IsClipboardFormatAvailable(Constants.CF_UNICODETEXT))
            return null;

        if (!TryOpenClipboard())
            return null;

        try
        {
            IntPtr hData = Win32.GetClipboardData(Constants.CF_UNICODETEXT);
            if (hData == IntPtr.Zero) return null;

            IntPtr ptr = Win32.GlobalLock(hData);
            if (ptr == IntPtr.Zero) return null;
            try
            {
                return Marshal.PtrToStringUni(ptr);
            }
            finally
            {
                Win32.GlobalUnlock(hData);
            }
        }
        finally
        {
            Win32.CloseClipboard();
        }
    }

    /// <summary>
    /// 清空剪贴板（不写入任何数据）。不触发防回环标志（不是写入操作）。
    /// 用于图片写入失败时清除上一条内容，避免目标应用粘出过期文本。
    /// </summary>
    public void ClearClipboard()
    {
        if (!Win32.OpenClipboard(IntPtr.Zero)) return;
        try { Win32.EmptyClipboard(); }
        finally { Win32.CloseClipboard(); }
    }

    /// <summary>
    /// 带重试地打开剪贴板（读路径专用）。
    /// 此前读路径单次尝试失败即返回 null，剪贴板被其他应用瞬时占用时整次
    /// WM_CLIPBOARDUPDATE 会被静默丢弃（漏采集）。有界重试（默认 4 次 × 5ms，约 20ms 上限）
    /// 覆盖绝大多数瞬时争用，同时把 UI 线程阻塞控制在可接受范围。
    /// </summary>
    private static bool TryOpenClipboard(int attempts = 4, int delayMs = 5)
    {
        for (int i = 0; i < attempts; i++)
        {
            if (Win32.OpenClipboard(IntPtr.Zero)) return true;
            if (i < attempts - 1) Thread.Sleep(delayMs); // 最后一次失败后不再空等
        }
        return false;
    }

    // ---------- 图片读写 ----------

    /// <summary>
    /// 读取剪贴板图片。按 CF_DIBV5 &gt; PNG &gt; CF_DIB 优先级。
    /// 返回 (BitmapSource, width, height) 或 null。不修改剪贴板，不触发防回环标志。
    /// 返回的 BitmapSource 已 Freeze（跨线程安全）。
    /// </summary>
    public (BitmapSource image, int width, int height)? GetClipboardImage()
    {
        // 优先级：DIBV5 > PNG > DIB
        uint[] formats = { Constants.CF_DIBV5, Constants.PngFormatId, Constants.CF_DIB };
        foreach (uint fmt in formats)
        {
            if (!Win32.IsClipboardFormatAvailable(fmt)) continue;
            var result = TryReadImage(fmt);
            if (result != null) return result;
        }
        return null;
    }

    private (BitmapSource image, int width, int height)? TryReadImage(uint format)
    {
        if (!TryOpenClipboard()) return null;
        try
        {
            IntPtr hData = Win32.GetClipboardData(format);
            if (hData == IntPtr.Zero) return null;
            IntPtr ptr = Win32.GlobalLock(hData);
            if (ptr == IntPtr.Zero) return null;
            try
            {
                // GlobalSize 接收 HGLOBAL 句柄（hData），非锁定指针
                long sizeLong = Win32.GlobalSize(hData).ToInt64();
                if (sizeLong <= 0 || sizeLong > int.MaxValue) return null;
                int size = (int)sizeLong;

                BitmapSource? image;
                if (format == Constants.PngFormatId)
                {
                    using var stream = new LockedClipboardStream(ptr, size, prefix: null);
                    image = DecodeBitmap(stream);
                }
                else
                {
                    // CF_DIB / CF_DIBV5：直接按段流式读取锁定的内存 + 14 字节 BMP 文件头，
                    // 不再分配 byte[size] 与 byte[14+size] 把 32MB+ 像素整块拷贝两遍（4K 图每次省约 65MB LOH）。
                    byte[]? prefix = BuildBmpFileHeader(ptr, size);
                    if (prefix == null) return null;
                    using var stream = new LockedClipboardStream(ptr, size, prefix);
                    image = DecodeBitmap(stream);
                }

                if (image != null) return (image, image.PixelWidth, image.PixelHeight);
            }
            finally
            {
                Win32.GlobalUnlock(hData);
            }
        }
        finally
        {
            Win32.CloseClipboard();
        }
        return null;
    }

    /// <summary>生成 14 字节 BITMAPFILEHEADER；DIB 数据非法（长度/头大小越界）时返回 null。</summary>
    internal static byte[]? BuildBmpFileHeader(IntPtr dibPtr, int dibLength)
    {
        if (dibLength < 40) return null;
        int biSize = Marshal.ReadInt32(dibPtr, 0);
        if (biSize <= 0 || (long)biSize > dibLength) return null;
        ushort bitCount = (ushort)Marshal.ReadInt16(dibPtr, 14);
        long paletteSize = bitCount <= 8 ? (1L << bitCount) * 4 : 0L;
        long offset = 14L + biSize + paletteSize;
        long fileSize = 14L + dibLength;
        if (offset > fileSize || fileSize > int.MaxValue) return null;

        byte[] header = new byte[14];
        header[0] = (byte)'B';
        header[1] = (byte)'M';
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(2, 4), (int)fileSize);
        // 6..9 保留位保持 0
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(10, 4), (int)offset);
        return header;
    }

    /// <summary>从流解码为已 Freeze 的 BitmapSource（OnLoad 确保返回前已读完，流随后即可释放）。</summary>
    internal static BitmapSource? DecodeBitmap(Stream stream)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 只读、可寻址的锁定剪贴板内存视图：先读可选的文件头 prefix，再按偏移从非托管指针 Marshal.Copy。
    /// 生命周期严格限制在 GlobalLock / GlobalUnlock 之间，解码器读到的字节与原「整段拷贝后拼接」完全一致。
    /// </summary>
    internal sealed class LockedClipboardStream : Stream
    {
        private readonly IntPtr _dataPtr;
        private readonly int _dataLength;
        private readonly byte[]? _prefix;
        private readonly int _prefixLength;
        private long _position;

        public LockedClipboardStream(IntPtr dataPtr, int dataLength, byte[]? prefix)
        {
            _dataPtr = dataPtr;
            _dataLength = dataLength;
            _prefix = prefix;
            _prefixLength = prefix?.Length ?? 0;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _prefixLength + (long)_dataLength;
        public override long Position { get => _position; set => _position = value < 0 ? throw new ArgumentOutOfRangeException(nameof(value)) : value; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (offset > buffer.Length - count) throw new ArgumentException("offset 与 count 超出缓冲区范围");

            long remaining = Length - _position;
            if (remaining <= 0 || count == 0) return 0;
            int toRead = (int)Math.Min(count, remaining);
            int written = 0;

            if (_position < _prefixLength)
            {
                int part = (int)Math.Min(_prefixLength - _position, toRead);
                Array.Copy(_prefix!, (int)_position, buffer, offset, part);
                _position += part;
                written += part;
            }

            if (written < toRead)
            {
                int dataOffset = checked((int)(_position - _prefixLength));
                int dataCount = toRead - written;
                Marshal.Copy(IntPtr.Add(_dataPtr, dataOffset), buffer, offset + written, dataCount);
                _position += dataCount;
                written += dataCount;
            }
            return written;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long next = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            if (next < 0) throw new IOException("不能将流位置移动到负值");
            _position = next;
            return _position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// 同步写入图片到剪贴板，含重试与超时（默认 250ms）。
    /// 同时写 PNG 与 CF_DIB 两种格式以兼容不同粘贴目标。
    /// 成功返回 true 且系统接管 hGlobal（勿 Free）；超时返回 false。
    /// 在 EmptyClipboard 成功后才置位 IsWritingClipboard（沿用已修复约定）。
    ///
    /// 注意：本方法会在调用线程上同步编码（O(W×H)）。低级键盘钩子路径必须改用
    /// <see cref="SetClipboardImageEncodedSync"/> + <see cref="ImageEncodeCache"/>，
    /// 否则大图编码会突破 LowLevelHooksTimeout 拖慢全系统输入。
    /// </summary>
    public bool SetClipboardImageSync(BitmapSource image, int timeoutMs = 250)
    {
        var pngBytes = ImageEncoding.EncodePng(image);
        var dibBytes = ImageEncoding.EncodeDib(image);
        if (pngBytes == null && dibBytes == null) return false;

        return SetClipboardImageEncodedSync(
            new EncodedImage { Png = pngBytes, Dib = dibBytes }, timeoutMs);
    }

    /// <summary>
    /// 用预编码字节流写图片剪贴板：Png/Dib 为 null 表示跳过该格式。
    ///
    /// 返回值语义（此前是缺陷）：**至少一种格式写入成功**才返回 true。旧实现无论
    /// 两路 SetClipboardData 是否全部失败都返回 true，调用方据此"乐观出队"，
    /// 结果剪贴板已被 EmptyClipboard 清空、目标应用粘出空白、队列条目永久丢失。
    /// </summary>
    internal bool SetClipboardImageEncodedSync(EncodedImage encoded, int timeoutMs = 150)
    {
        if (encoded.Png == null && encoded.Dib == null) return false;

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (!Win32.OpenClipboard(IntPtr.Zero))
            {
                Thread.Sleep(5);
                continue;
            }
            try
            {
                // 防回环：EmptyClipboard 成功后才置位（失败不产生 WM_CLIPBOARDUPDATE，置位将无法清位）
                if (!Win32.EmptyClipboard())
                    return false;
                _state.IsWritingClipboard = true;

                // 两种格式各自独立成败：任一成功即视为本次写入成功（目标可按支持格式取用）
                bool pngOk = encoded.Png != null && WriteClipboardFormat(Constants.PngFormatId, encoded.Png);
                bool dibOk = encoded.Dib != null && WriteClipboardFormat(Constants.CF_DIB, encoded.Dib);
                return pngOk || dibOk;
            }
            finally
            {
                Win32.CloseClipboard();
            }
        }
        return false;
    }

    /// <summary>
    /// 写入一种剪贴板格式。分配失败或 SetClipboardData 失败均返回 false 并自行释放内存。
    /// </summary>
    private static bool WriteClipboardFormat(uint format, byte[] data)
    {
        IntPtr hGlobal = WriteDataToClipboard(data);
        if (hGlobal == IntPtr.Zero) return false;
        if (Win32.SetClipboardData(format, hGlobal) == IntPtr.Zero)
        {
            Win32.GlobalFree(hGlobal); // 系统没接管，自己释放
            return false;
        }
        return true; // 成功：系统接管 hGlobal，不要 Free
    }

    /// <summary>
    /// 分配全局内存并拷贝数据。返回 hGlobal（调用方负责在 SetClipboardData 失败时 GlobalFree）。
    /// </summary>
    private static IntPtr WriteDataToClipboard(byte[] data)
    {
        IntPtr hGlobal = Win32.GlobalAlloc(Constants.GMEM_MOVEABLE, (IntPtr)data.Length);
        if (hGlobal == IntPtr.Zero) return IntPtr.Zero;
        IntPtr ptr = Win32.GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero)
        {
            Win32.GlobalFree(hGlobal);
            return IntPtr.Zero;
        }
        try
        {
            Marshal.Copy(data, 0, ptr, data.Length);
        }
        finally
        {
            Win32.GlobalUnlock(hGlobal);
        }
        return hGlobal; // 系统接管，调用方成功后不要 Free
    }
}
