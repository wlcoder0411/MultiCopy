using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MultiCopy.Services;

/// <summary>
/// 一条图片的剪贴板预编码结果。任一路为 null 表示该格式未编码（或被跳过）。
/// </summary>
internal sealed class EncodedImage
{
    /// <summary>PNG 字节流（剪贴板格式 "PNG"）。</summary>
    public byte[]? Png { get; init; }

    /// <summary>CF_DIB 字节流（BITMAPINFOHEADER + bottom-up 像素）。</summary>
    public byte[]? Dib { get; init; }

    /// <summary>两份字节流的总字节数，供缓存做容量淘汰。</summary>
    public long TotalBytes => (Png?.LongLength ?? 0) + (Dib?.LongLength ?? 0);
}

/// <summary>
/// 图片编码工具：把已 Freeze 的 BitmapSource 编码为剪贴板所需的 PNG / CF_DIB 字节流。
///
/// 为什么独立成纯函数：编码是 O(W×H) 的重活（4096² 图约 64MB 像素 + 同量临时缓冲），
/// 而低级键盘钩子回调受系统 LowLevelHooksTimeout（默认 300ms）约束，在钩子里编码会拖慢
/// 全系统输入、甚至被系统摘钩。因此必须能在后台线程预编码。
///
/// 线程安全前提：输入位图必须已 Freeze（ImageClipboardItem.Image 满足）。
/// 刻意不使用 WriteableBitmap：它在创建线程上有亲和性，后台线程构造后跨线程读取会抛异常；
/// BitmapSource.CopyPixels 在 Freeze 后可安全跨线程调用。
/// </summary>
internal static class ImageEncoding
{
    /// <summary>BITMAPINFOHEADER 固定 40 字节。</summary>
    private const int DibHeaderSize = 40;

    /// <summary>编码为 PNG 字节流。失败返回 null（不抛异常，调用方按"编码失败"降级）。</summary>
    public static byte[]? EncodePng(BitmapSource image)
    {
        try
        {
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(image));
            using var ms = new MemoryStream();
            enc.Save(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 编码为 CF_DIB 字节流（BITMAPINFOHEADER + 像素，bottom-up）。
    /// 只分配目标缓冲一份：锁定后直接让 WIC 把每一行像素写进对应的 bottom-up 位置，
    /// 省掉整张全图的临时 pixels 数组与二次 BlockCopy（4K 图每次省 32MB 分配与一次 32MB 拷贝）。
    /// </summary>
    public static byte[]? EncodeDib(BitmapSource image)
    {
        try
        {
            // 统一转 Bgra32（32 位含 alpha），与原实现一致；已是 Bgra32 时直接用原图，省一次格式转换包装
            BitmapSource converted = image.Format == PixelFormats.Bgra32
                ? image
                : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
            converted.Freeze();

            int width = converted.PixelWidth;
            int height = converted.PixelHeight;
            long strideLong = (long)width * 4;
            long pixelBytes = strideLong * height;

            // 单块托管数组上限 2GB：超大图直接放弃（宁可不缓存，也不抛到钩子里）
            if (strideLong > int.MaxValue || pixelBytes > int.MaxValue - DibHeaderSize) return null;

            int stride = (int)strideLong;
            var buffer = new byte[DibHeaderSize + (int)pixelBytes];
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0), DibHeaderSize);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4), width);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(8), height); // biHeight（正数=bottom-up）
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(12), 1);    // biPlanes
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(14), 32);   // biBitCount
            // biCompression = BI_RGB 与 24..39 字节：数组默认全 0
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(20), (int)pixelBytes);

            var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                IntPtr basePtr = handle.AddrOfPinnedObject();
                for (int y = 0; y < height; y++)
                {
                    IntPtr rowDest = IntPtr.Add(basePtr, DibHeaderSize + (height - 1 - y) * stride);
                    converted.CopyPixels(new Int32Rect(0, y, width, 1), rowDest, stride, stride);
                }
            }
            finally
            {
                handle.Free();
            }

            return buffer;
        }
        catch
        {
            return null;
        }
    }
}
