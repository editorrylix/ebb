using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Storage.Streams;

namespace Earshot.App.Services;

/// <summary>
/// The few bits of Windows that NowPlayingService needs beyond the media controls, done through
/// plain COM so the app ships a tiny WinRT projection instead of the whole 24 MB Windows SDK one.
/// </summary>
internal static class StoreApp
{
    /// <summary>Every byte of a WinRT stream (album art: tens of KB).</summary>
    public static byte[] ReadAll(IRandomAccessStream stream)
    {
        IntPtr winrt = WinRT.MarshalInterface<IRandomAccessStream>.FromManaged(stream);
        try
        {
            Marshal.ThrowExceptionForHR(CreateStreamOverRandomAccessStream(winrt, typeof(IStream).GUID, out var com));
            var native = (IStream)Marshal.GetObjectForIUnknown(com);
            Marshal.Release(com);
            try
            {
                var result = new MemoryStream();
                var chunk = new byte[64 * 1024];
                IntPtr read = Marshal.AllocHGlobal(sizeof(int));
                try
                {
                    while (true)
                    {
                        native.Read(chunk, chunk.Length, read);
                        int n = Marshal.ReadInt32(read);
                        if (n <= 0) break;
                        result.Write(chunk, 0, n);
                    }
                }
                finally { Marshal.FreeHGlobal(read); }
                return result.ToArray();
            }
            finally { Marshal.ReleaseComObject(native); }
        }
        finally { Marshal.Release(winrt); }
    }

    /// <summary>A Store app's display name and logo from its AppUserModelID, through the shell's Apps folder.</summary>
    public static (string? Name, BitmapSource? Logo) Read(string aumid, int size = 64)
    {
        SHCreateItemFromParsingName(@"shell:AppsFolder\" + aumid, IntPtr.Zero, typeof(IShellItem).GUID, out var item);
        try
        {
            string? name = null;
            if (item.GetDisplayName(0 /* SIGDN_NORMALDISPLAY */, out var text) == 0)
            {
                name = Marshal.PtrToStringUni(text);
                Marshal.FreeCoTaskMem(text);
            }
            return (name, Logo((IShellItemImageFactory)item, size));
        }
        finally { Marshal.ReleaseComObject(item); }
    }

    private static BitmapSource? Logo(IShellItemImageFactory factory, int size)
    {
        if (factory.GetImage(new NativeSize { Width = size, Height = size }, 0x4 /* SIIGBF_ICONONLY */, out var bitmap) != 0) return null;
        try
        {
            if (GetObject(bitmap, Marshal.SizeOf<DibSection>(), out var dib) == 0 || dib.Bits == IntPtr.Zero || dib.BitsPixel != 32) return null;
            int height = Math.Abs(dib.Height);
            BitmapSource image = BitmapSource.Create(dib.Width, height, 96, 96, PixelFormats.Pbgra32, null, dib.Bits, dib.WidthBytes * height, dib.WidthBytes);
            // A positive header height means the rows are stored bottom-up.
            if (dib.HeaderHeight > 0) image = new TransformedBitmap(image, new ScaleTransform(1, -1));
            image.Freeze();
            return image;
        }
        finally { DeleteObject(bitmap); }
    }

    [DllImport("shcore.dll")]
    private static extern int CreateStreamOverRandomAccessStream(IntPtr randomAccessStream, in Guid riid, out IntPtr stream);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr bindContext, in Guid riid, out IShellItem item);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr handle, int size, out DibSection dib);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler();
        void GetParent();
        [PreserveSig] int GetDisplayName(int sigdn, out IntPtr name);
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(NativeSize size, int flags, out IntPtr bitmap);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize { public int Width, Height; }

    // DIBSECTION: a BITMAP followed by the BITMAPINFOHEADER (only the fields read here are named).
    [StructLayout(LayoutKind.Sequential)]
    private struct DibSection
    {
        public int Type, Width, Height, WidthBytes;
        public ushort Planes, BitsPixel;
        public IntPtr Bits;
        public int HeaderSize, HeaderWidth, HeaderHeight;
        public ushort HeaderPlanes, HeaderBitCount;
        public int Compression, SizeImage, XPels, YPels, ClrUsed, ClrImportant;
        public int Mask0, Mask1, Mask2;
        public IntPtr Section;
        public int Offset;
    }
}
