using System.Runtime.InteropServices;

namespace Rpdf.Core.Rendering;

public sealed unsafe class WinRtPdfDocument : IDisposable
{
    private IntPtr _iStream;
    private IntPtr _iRandomAccessStream;
    private IntPtr _iPdfDocument;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    public uint PageCount { get; }
    public bool IsPasswordProtected { get; }

    internal WinRtPdfDocument(IntPtr iStream, IntPtr iRandomAccessStream, IntPtr iPdfDocument, uint pageCount, bool isPasswordProtected)
    {
        _iStream = iStream;
        _iRandomAccessStream = iRandomAccessStream;
        _iPdfDocument = iPdfDocument;
        PageCount = pageCount;
        IsPasswordProtected = isPasswordProtected;
    }

    public static Task<WinRtPdfDocument> LoadAsync(byte[] pdfBytes, string? password = null)
    {
        return Task.Run(() => LoadSync(pdfBytes, password));
    }

    public static WinRtPdfDocument LoadSync(byte[] pdfBytes, string? password = null)
    {
        WinRtPdfInterop.EnsureRoInitialized();
        if (pdfBytes == null || pdfBytes.Length == 0)
            throw new ArgumentException("PDF 数据不能为空。", nameof(pdfBytes));

        IntPtr pStream = IntPtr.Zero;
        IntPtr pRas = IntPtr.Zero;
        IntPtr pFactory = IntPtr.Zero;
        IntPtr pAsyncOp = IntPtr.Zero;
        IntPtr pDocRaw = IntPtr.Zero;
        IntPtr pDoc = IntPtr.Zero;
        IntPtr hPwd = IntPtr.Zero;

        try
        {
            pStream = WinRtPdfInterop.SHCreateMemStream(pdfBytes, (uint)pdfBytes.Length);
            if (pStream == IntPtr.Zero)
                throw new InvalidOperationException("SHCreateMemStream 创建内存流失败。");

            Guid iidRas = WinRtPdfInterop.IID_IRandomAccessStream;
            int hr = WinRtPdfInterop.CreateRandomAccessStreamOverStream(pStream, 0, ref iidRas, out pRas);
            WinRtPdfInterop.ThrowIfFailed(hr, "CreateRandomAccessStreamOverStream");

            pFactory = WinRtPdfInterop.GetActivationFactory("Windows.Data.Pdf.PdfDocument", WinRtPdfInterop.IID_IPdfDocumentStatics);

            if (password != null)
            {
                hr = WinRtPdfInterop.WindowsCreateString(password, (uint)password.Length, out hPwd);
                WinRtPdfInterop.ThrowIfFailed(hr, "WindowsCreateString");

                var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, out IntPtr, int>)WinRtPdfInterop.GetVtableSlot(pFactory, 9);
                hr = fn(pFactory, pRas, hPwd, out pAsyncOp);
            }
            else
            {
                var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)WinRtPdfInterop.GetVtableSlot(pFactory, 8);
                hr = fn(pFactory, pRas, out pAsyncOp);
            }
            WinRtPdfInterop.ThrowIfFailed(hr, "IPdfDocumentStatics.LoadFromStreamAsync");

            WinRtPdfInterop.WaitAsyncInfo(pAsyncOp);

            var getResults = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)WinRtPdfInterop.GetVtableSlot(pAsyncOp, 8);
            hr = getResults(pAsyncOp, out pDocRaw);
            WinRtPdfInterop.ThrowIfFailed(hr, "IAsyncOperation<PdfDocument>.GetResults");

            Guid iidDoc = WinRtPdfInterop.IID_IPdfDocument;
            hr = Marshal.QueryInterface(pDocRaw, in iidDoc, out pDoc);
            WinRtPdfInterop.ThrowIfFailed(hr, "QueryInterface(IPdfDocument)");

            var getCount = (delegate* unmanaged[Stdcall]<IntPtr, out uint, int>)WinRtPdfInterop.GetVtableSlot(pDoc, 7);
            hr = getCount(pDoc, out uint count);
            WinRtPdfInterop.ThrowIfFailed(hr, "IPdfDocument.get_PageCount");

            var getProt = (delegate* unmanaged[Stdcall]<IntPtr, out byte, int>)WinRtPdfInterop.GetVtableSlot(pDoc, 8);
            hr = getProt(pDoc, out byte prot);
            WinRtPdfInterop.ThrowIfFailed(hr, "IPdfDocument.get_IsPasswordProtected");

            var doc = new WinRtPdfDocument(pStream, pRas, pDoc, count, prot != 0);
            pStream = IntPtr.Zero;
            pRas = IntPtr.Zero;
            pDoc = IntPtr.Zero;
            return doc;
        }
        finally
        {
            if (hPwd != IntPtr.Zero) WinRtPdfInterop.WindowsDeleteString(hPwd);
            if (pDoc != IntPtr.Zero) Marshal.Release(pDoc);
            if (pDocRaw != IntPtr.Zero) Marshal.Release(pDocRaw);
            if (pAsyncOp != IntPtr.Zero) Marshal.Release(pAsyncOp);
            if (pFactory != IntPtr.Zero) Marshal.Release(pFactory);
            if (pRas != IntPtr.Zero) Marshal.Release(pRas);
            if (pStream != IntPtr.Zero) Marshal.Release(pStream);
        }
    }

    public Task<(double WidthPt, double HeightPt)> GetPageSizeAsync(uint pageIndex)
    {
        return Task.Run(() =>
        {
            _gate.Wait();
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                WinRtPdfInterop.EnsureRoInitialized();
                IntPtr pPage = GetPagePtr(pageIndex);
                try
                {
                    var getSize = (delegate* unmanaged[Stdcall]<IntPtr, out WinRtSize, int>)WinRtPdfInterop.GetVtableSlot(pPage, 10);
                    int hr = getSize(pPage, out WinRtSize sz);
                    WinRtPdfInterop.ThrowIfFailed(hr, "IPdfPage.get_Size");
                    return ((double)sz.Width, (double)sz.Height);
                }
                finally
                {
                    Marshal.Release(pPage);
                }
            }
            finally
            {
                _gate.Release();
            }
        });
    }

    public Task<byte[]> RenderPageToPngAsync(uint pageIndex, double zoomScale = 1.5, uint? targetMaxWidth = null)
    {
        return Task.Run(() => RenderPageToPngSync(pageIndex, zoomScale, targetMaxWidth));
    }

    public byte[] RenderPageToPngSync(uint pageIndex, double zoomScale = 1.5, uint? targetMaxWidth = null)
    {
        _gate.Wait();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            WinRtPdfInterop.EnsureRoInitialized();

            if (pageIndex >= PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageIndex));

            IntPtr pPage = IntPtr.Zero;
            IntPtr pOutStream = IntPtr.Zero;
            IntPtr pOutRas = IntPtr.Zero;
            IntPtr pOptsInsp = IntPtr.Zero;
            IntPtr pOpts = IntPtr.Zero;
            IntPtr pAsyncAction = IntPtr.Zero;

            try
            {
                pPage = GetPagePtr(pageIndex);

                var getSize = (delegate* unmanaged[Stdcall]<IntPtr, out WinRtSize, int>)WinRtPdfInterop.GetVtableSlot(pPage, 10);
                int hr = getSize(pPage, out WinRtSize sz);
                WinRtPdfInterop.ThrowIfFailed(hr, "IPdfPage.get_Size");

                uint destW, destH;
                if (targetMaxWidth.HasValue && targetMaxWidth.Value > 0 && sz.Width > 0)
                {
                    destW = targetMaxWidth.Value;
                    destH = Math.Max(1, (uint)Math.Round(sz.Height * (destW / (double)sz.Width)));
                }
                else
                {
                    destW = Math.Max(1, (uint)Math.Round(sz.Width * zoomScale));
                    destH = Math.Max(1, (uint)Math.Round(sz.Height * zoomScale));
                }

                pOutStream = WinRtPdfInterop.SHCreateMemStream(null, 0);
                if (pOutStream == IntPtr.Zero)
                    throw new InvalidOperationException("SHCreateMemStream 输出流创建失败。");

                Guid iidRas = WinRtPdfInterop.IID_IRandomAccessStream;
                hr = WinRtPdfInterop.CreateRandomAccessStreamOverStream(pOutStream, 0, ref iidRas, out pOutRas);
                WinRtPdfInterop.ThrowIfFailed(hr, "CreateRandomAccessStreamOverStream(Out)");

                pOptsInsp = WinRtPdfInterop.ActivateInstance("Windows.Data.Pdf.PdfPageRenderOptions");
                Guid iidOpts = WinRtPdfInterop.IID_IPdfPageRenderOptions;
                hr = Marshal.QueryInterface(pOptsInsp, in iidOpts, out pOpts);
                WinRtPdfInterop.ThrowIfFailed(hr, "QueryInterface(IPdfPageRenderOptions)");

                var putW = (delegate* unmanaged[Stdcall]<IntPtr, uint, int>)WinRtPdfInterop.GetVtableSlot(pOpts, 9);
                var putH = (delegate* unmanaged[Stdcall]<IntPtr, uint, int>)WinRtPdfInterop.GetVtableSlot(pOpts, 11);
                var putIgnoreHc = (delegate* unmanaged[Stdcall]<IntPtr, byte, int>)WinRtPdfInterop.GetVtableSlot(pOpts, 15);
                WinRtPdfInterop.ThrowIfFailed(putW(pOpts, destW), "put_DestinationWidth");
                WinRtPdfInterop.ThrowIfFailed(putH(pOpts, destH), "put_DestinationHeight");
                WinRtPdfInterop.ThrowIfFailed(putIgnoreHc(pOpts, 1), "put_IsIgnoringHighContrast");

                var renderFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, out IntPtr, int>)WinRtPdfInterop.GetVtableSlot(pPage, 7);
                hr = renderFn(pPage, pOutRas, pOpts, out pAsyncAction);
                WinRtPdfInterop.ThrowIfFailed(hr, "IPdfPage.RenderToStreamAsyncWithOptions");

                WinRtPdfInterop.WaitAsyncInfo(pAsyncAction);
                var getResults = (delegate* unmanaged[Stdcall]<IntPtr, int>)WinRtPdfInterop.GetVtableSlot(pAsyncAction, 8);
                WinRtPdfInterop.ThrowIfFailed(getResults(pAsyncAction), "IAsyncAction.GetResults");

                return WinRtPdfInterop.ReadAllComStreamBytes(pOutStream);
            }
            finally
            {
                if (pAsyncAction != IntPtr.Zero) Marshal.Release(pAsyncAction);
                if (pOpts != IntPtr.Zero) Marshal.Release(pOpts);
                if (pOptsInsp != IntPtr.Zero) Marshal.Release(pOptsInsp);
                if (pOutRas != IntPtr.Zero) Marshal.Release(pOutRas);
                if (pOutStream != IntPtr.Zero) Marshal.Release(pOutStream);
                if (pPage != IntPtr.Zero) Marshal.Release(pPage);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private IntPtr GetPagePtr(uint pageIndex)
    {
        var getPage = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)WinRtPdfInterop.GetVtableSlot(_iPdfDocument, 6);
        int hr = getPage(_iPdfDocument, pageIndex, out IntPtr pRaw);
        WinRtPdfInterop.ThrowIfFailed(hr, "IPdfDocument.GetPage");
        try
        {
            Guid iidPage = WinRtPdfInterop.IID_IPdfPage;
            hr = Marshal.QueryInterface(pRaw, in iidPage, out IntPtr pPage);
            WinRtPdfInterop.ThrowIfFailed(hr, "QueryInterface(IPdfPage)");
            return pPage;
        }
        finally
        {
            Marshal.Release(pRaw);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_iPdfDocument != IntPtr.Zero) { Marshal.Release(_iPdfDocument); _iPdfDocument = IntPtr.Zero; }
        if (_iRandomAccessStream != IntPtr.Zero) { Marshal.Release(_iRandomAccessStream); _iRandomAccessStream = IntPtr.Zero; }
        if (_iStream != IntPtr.Zero) { Marshal.Release(_iStream); _iStream = IntPtr.Zero; }
        _gate.Dispose();
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct WinRtSize
{
    public float Width;
    public float Height;
}

internal static unsafe class WinRtPdfInterop
{
    internal static readonly Guid IID_IPdfDocumentStatics = new("433a0b5f-c007-4788-90f2-08143d922599");
    internal static readonly Guid IID_IPdfDocument = new("ac7ebedd-80fa-4089-846e-81b77ff5a86c");
    internal static readonly Guid IID_IPdfPage = new("9db4b0c8-5320-4cfc-ad76-493fdad0e594");
    internal static readonly Guid IID_IPdfPageRenderOptions = new("3c98056f-b7cf-4c29-9a04-52d90267f425");
    internal static readonly Guid IID_IRandomAccessStream = new("905a0fe1-bc53-11df-8c49-001e4fc686da");
    internal static readonly Guid IID_IAsyncInfo = new("00000036-0000-0000-c000-000000000046");

    [DllImport("combase.dll")]
    private static extern int RoInitialize(int initType);

    [DllImport("combase.dll")]
    internal static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string sourceString, uint length, out IntPtr hstring);

    [DllImport("combase.dll")]
    internal static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll")]
    private static extern int RoActivateInstance(IntPtr activatableClassId, out IntPtr instance);

    [DllImport("shlwapi.dll")]
    internal static extern IntPtr SHCreateMemStream(byte[]? pInit, uint cbInit);

    [DllImport("shcore.dll")]
    internal static extern int CreateRandomAccessStreamOverStream(IntPtr stream, uint options, ref Guid riid, out IntPtr ppv);

    internal static void EnsureRoInitialized()
    {
        int hr = RoInitialize(1); // RO_INIT_MULTITHREADED
        // S_OK (0), S_FALSE (1), or RPC_E_CHANGED_MODE (0x80010106) are all valid
        if (hr < 0 && hr != unchecked((int)0x80010106))
            Marshal.ThrowExceptionForHR(hr);
    }

    internal static IntPtr GetVtableSlot(IntPtr comPtr, int slotIndex)
    {
        IntPtr vtable = *(IntPtr*)comPtr;
        return *((IntPtr*)vtable + slotIndex);
    }

    internal static IntPtr GetActivationFactory(string className, Guid iid)
    {
        ThrowIfFailed(WindowsCreateString(className, (uint)className.Length, out IntPtr hClass), "WindowsCreateString");
        try
        {
            ThrowIfFailed(RoGetActivationFactory(hClass, ref iid, out IntPtr factory), $"RoGetActivationFactory({className})");
            return factory;
        }
        finally
        {
            WindowsDeleteString(hClass);
        }
    }

    internal static IntPtr ActivateInstance(string className)
    {
        ThrowIfFailed(WindowsCreateString(className, (uint)className.Length, out IntPtr hClass), "WindowsCreateString");
        try
        {
            ThrowIfFailed(RoActivateInstance(hClass, out IntPtr instance), $"RoActivateInstance({className})");
            return instance;
        }
        finally
        {
            WindowsDeleteString(hClass);
        }
    }

    internal static void WaitAsyncInfo(IntPtr asyncObj)
    {
        Guid iidInfo = IID_IAsyncInfo;
        ThrowIfFailed(Marshal.QueryInterface(asyncObj, in iidInfo, out IntPtr pInfo), "QueryInterface(IAsyncInfo)");
        try
        {
            var getStatus = (delegate* unmanaged[Stdcall]<IntPtr, out int, int>)GetVtableSlot(pInfo, 7);
            var getError = (delegate* unmanaged[Stdcall]<IntPtr, out int, int>)GetVtableSlot(pInfo, 8);

            while (true)
            {
                ThrowIfFailed(getStatus(pInfo, out int status), "IAsyncInfo.get_Status");
                if (status == 1) // Completed
                    return;
                if (status == 2) // Canceled
                    throw new OperationCanceledException("WinRT PDF 异步操作被取消。");
                if (status == 3) // Error
                {
                    getError(pInfo, out int errHr);
                    Marshal.ThrowExceptionForHR(errHr != 0 ? errHr : unchecked((int)0x80004005));
                }
                Thread.Sleep(3);
            }
        }
        finally
        {
            Marshal.Release(pInfo);
        }
    }

    internal static byte[] ReadAllComStreamBytes(IntPtr pStream)
    {
        var seek = (delegate* unmanaged[Stdcall]<IntPtr, long, uint, out ulong, int>)GetVtableSlot(pStream, 5);
        var read = (delegate* unmanaged[Stdcall]<IntPtr, byte*, uint, out uint, int>)GetVtableSlot(pStream, 3);

        ThrowIfFailed(seek(pStream, 0, 2 /* STREAM_SEEK_END */, out ulong endPos), "IStream.Seek(END)");
        ThrowIfFailed(seek(pStream, 0, 0 /* STREAM_SEEK_SET */, out _), "IStream.Seek(SET)");

        if (endPos == 0) return [];
        byte[] result = new byte[checked((int)endPos)];
        fixed (byte* ptr = result)
        {
            int offset = 0;
            while (offset < result.Length)
            {
                uint toRead = (uint)(result.Length - offset);
                int hr = read(pStream, ptr + offset, toRead, out uint readBytes);
                ThrowIfFailed(hr, "IStream.Read");
                if (readBytes == 0) break;
                offset += (int)readBytes;
            }
        }
        return result;
    }

    internal static void ThrowIfFailed(int hr, string api)
    {
        if (hr < 0)
            throw new ExternalException($"WinRT 调用失败 [{api}]: 0x{hr:X8}", hr);
    }
}
