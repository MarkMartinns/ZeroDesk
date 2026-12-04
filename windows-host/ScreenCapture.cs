using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ZeroDeskHost
{
    public unsafe class ScreenCapture : IDisposable
    {
        public int ScreenWidth { get; private set; }
        public int ScreenHeight { get; private set; }
        public int OutputWidth { get; private set; }
        public int OutputHeight { get; private set; }
        public bool UsingDxgi { get; private set; }
        public ushort LastCursorNormX { get; private set; }
        public ushort LastCursorNormY { get; private set; }

        private IntPtr _device = IntPtr.Zero;
        private IntPtr _context = IntPtr.Zero;
        private IntPtr _duplication = IntPtr.Zero;
        private IntPtr _stagingTex = IntPtr.Zero;
        private uint _stagingFormat;
        private string _attachedDesktopName = "";
        private bool _onSecureDesktop;
        private int _lastDesktopCheckTick;
        private bool _disposed;

        // Cached GDI fallback buffers
        private Bitmap _gdiBitmap;
        private Graphics _gdiGraphics;

        // Cached cursor bitmap (avoid redrawing icon every frame)
        private IntPtr _lastCursorHandle = IntPtr.Zero;
        private byte[] _cursorPixels;
        private int _cursorW, _cursorH, _cursorHotX, _cursorHotY;
        private int _lastCursorX = -9999, _lastCursorY = -9999;

        // Clean desktop BGRA buffer (without cursor) + composited output BGRA buffer (with cursor)
        private byte[] _bgraBuffer;
        private byte[] _compositedBuffer;
        private int _bgraStride;
        private bool _hasValidDesktopFrame;

        private static readonly Guid IID_IDXGIDevice = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
        private static readonly Guid IID_IDXGIOutput1 = new Guid("00cddea8-939b-4b83-a340-a685226666cc");
        private static readonly Guid IID_ID3D11Texture2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

        [DllImport("d3d11.dll", ExactSpelling = true)]
        private static extern int D3D11CreateDevice(
            IntPtr pAdapter,
            int DriverType,
            IntPtr Software,
            uint Flags,
            [MarshalAs(UnmanagedType.LPArray)] int[] pFeatureLevels,
            uint FeatureLevels,
            uint SDKVersion,
            out IntPtr ppDevice,
            out int pFeatureLevel,
            out IntPtr ppImmediateContext);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        private static extern bool GetCursorInfo(ref CURSORINFO pci);

        [DllImport("user32.dll")]
        private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

        [DllImport("user32.dll")]
        private static extern IntPtr CopyIcon(IntPtr hIcon);

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll")]
        private static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon, int cxWidth, int cyWidth, uint istepIfAniCur, IntPtr hbrFlickerFreeDraw, uint diFlags);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height, IntPtr hdcSrc, int xSrc, int ySrc, uint rop);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetThreadDesktop(IntPtr hDesktop);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseDesktop(IntPtr hDesktop);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool GetUserObjectInformationW(IntPtr hObj, int nIndex, byte[] pvInfo, int nLength, out int lpnLengthNeeded);

        private const uint SRCCOPY = 0x00CC0020;
        private const uint CAPTUREBLT = 0x40000000;
        private const uint DESKTOP_READ_SWITCH = 0x01FF;
        private const int UOI_NAME = 2;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct CURSORINFO
        {
            public int cbSize;
            public int flags;
            public IntPtr hCursor;
            public POINT ptScreenPos;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ICONINFO
        {
            public bool fIcon;
            public int xHotspot;
            public int yHotspot;
            public IntPtr hbmMask;
            public IntPtr hbmColor;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DXGI_SAMPLE_DESC { public uint Count; public uint Quality; }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_TEXTURE2D_DESC
        {
            public uint Width;
            public uint Height;
            public uint MipLevels;
            public uint ArraySize;
            public uint Format;
            public DXGI_SAMPLE_DESC SampleDesc;
            public uint Usage;
            public uint BindFlags;
            public uint CPUAccessFlags;
            public uint MiscFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_MAPPED_SUBRESOURCE
        {
            public IntPtr pData;
            public uint RowPitch;
            public uint DepthPitch;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DXGI_OUTDUPL_POINTER_POSITION
        {
            public int X;
            public int Y;
            public int Visible;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DXGI_OUTDUPL_FRAME_INFO
        {
            public long LastPresentTime;
            public long LastMouseUpdateTime;
            public uint AccumulatedFrames;
            public int RectsCoalesced;
            public int ProtectedContentMaskedOut;
            public DXGI_OUTDUPL_POINTER_POSITION PointerPosition;
            public uint TotalMetadataBufferSize;
            public uint PointerShapeBufferSize;
        }

        // COM Delegates
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int QueryInterfaceDel(IntPtr thisPtr, ref Guid riid, out IntPtr ppv);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetAdapterDel(IntPtr thisPtr, out IntPtr ppAdapter);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int EnumOutputsDel(IntPtr thisPtr, uint output, out IntPtr ppOutput);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DuplicateOutputDel(IntPtr thisPtr, IntPtr pDevice, out IntPtr ppOutputDuplication);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int AcquireNextFrameDel(IntPtr thisPtr, uint timeoutMs, out DXGI_OUTDUPL_FRAME_INFO frameInfo, out IntPtr ppDesktopResource);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ReleaseFrameDel(IntPtr thisPtr);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void GetDescTex2DDel(IntPtr thisPtr, out D3D11_TEXTURE2D_DESC desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateTexture2DDel(IntPtr thisPtr, ref D3D11_TEXTURE2D_DESC desc, IntPtr initialData, out IntPtr ppTex);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void CopyResourceDel(IntPtr thisPtr, IntPtr dst, IntPtr src);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int MapDel(IntPtr thisPtr, IntPtr resource, uint subresource, uint mapType, uint mapFlags, out D3D11_MAPPED_SUBRESOURCE mapped);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void UnmapDel(IntPtr thisPtr, IntPtr resource, uint subresource);

        private static T GetVTable<T>(IntPtr comPtr, int slot) where T : class
        {
            IntPtr vtable = Marshal.ReadIntPtr(comPtr);
            IntPtr fnPtr = Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer(fnPtr, typeof(T)) as T;
        }

        private static void SafeRelease(ref IntPtr ptr)
        {
            if (ptr != IntPtr.Zero)
            {
                Marshal.Release(ptr);
                ptr = IntPtr.Zero;
            }
        }

        public ScreenCapture(int maxWidth = 0, int maxHeight = 0)
        {
            ScreenWidth = GetSystemMetrics(0);
            ScreenHeight = GetSystemMetrics(1);
            if (ScreenWidth <= 0) ScreenWidth = 1366;
            if (ScreenHeight <= 0) ScreenHeight = 768;

            ComputeOutputDimensions(maxWidth, maxHeight);
            _bgraStride = ScreenWidth * 4;
            _bgraBuffer = new byte[_bgraStride * ScreenHeight];
            _compositedBuffer = new byte[_bgraStride * ScreenHeight];

            InitDxgi();
        }

        private void ComputeOutputDimensions(int maxWidth, int maxHeight)
        {
            int w = ScreenWidth;
            int h = ScreenHeight;
            if (maxWidth > 0 && maxHeight > 0 && (w > maxWidth || h > maxHeight))
            {
                double scale = Math.Min((double)maxWidth / w, (double)maxHeight / h);
                w = (int)Math.Round(w * scale);
                h = (int)Math.Round(h * scale);
            }
            // Ensure even dimensions for NV12 & H.264
            OutputWidth = Math.Max(320, w & ~1);
            OutputHeight = Math.Max(180, h & ~1);
        }

        public void SetTargetResolution(int maxWidth, int maxHeight)
        {
            ComputeOutputDimensions(maxWidth, maxHeight);
        }

        private bool InitDxgi()
        {
            CleanupDxgi();
            UsingDxgi = false;

            try
            {
                int[] featureLevels = { 0xb100, 0xb000, 0xa100, 0xa000 };
                int fl;
                // D3D_DRIVER_TYPE_HARDWARE = 1, D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20, D3D11_SDK_VERSION = 7
                int hr = D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0x20, featureLevels, (uint)featureLevels.Length, 7, out _device, out fl, out _context);
                if (hr < 0 || _device == IntPtr.Zero) return false;

                Guid gid = IID_IDXGIDevice;
                IntPtr dxgiDevice;
                hr = GetVTable<QueryInterfaceDel>(_device, 0)(_device, ref gid, out dxgiDevice);
                if (hr < 0) { CleanupDxgi(); return false; }

                IntPtr adapter = IntPtr.Zero;
                IntPtr output = IntPtr.Zero;
                IntPtr output1 = IntPtr.Zero;
                try
                {
                    hr = GetVTable<GetAdapterDel>(dxgiDevice, 7)(dxgiDevice, out adapter);
                    if (hr < 0) return false;

                    hr = GetVTable<EnumOutputsDel>(adapter, 7)(adapter, 0, out output);
                    if (hr < 0) return false;

                    Guid oid = IID_IDXGIOutput1;
                    hr = GetVTable<QueryInterfaceDel>(output, 0)(output, ref oid, out output1);
                    if (hr < 0) return false;

                    hr = GetVTable<DuplicateOutputDel>(output1, 22)(output1, _device, out _duplication);
                    if (hr < 0 || _duplication == IntPtr.Zero) return false;

                    UsingDxgi = true;
                    return true;
                }
                finally
                {
                    SafeRelease(ref output1);
                    SafeRelease(ref output);
                    SafeRelease(ref adapter);
                    SafeRelease(ref dxgiDevice);
                    if (!UsingDxgi) CleanupDxgi();
                }
            }
            catch
            {
                CleanupDxgi();
                return false;
            }
        }

        private void CleanupDxgi()
        {
            SafeRelease(ref _stagingTex);
            SafeRelease(ref _duplication);
            SafeRelease(ref _context);
            SafeRelease(ref _device);
            UsingDxgi = false;
        }

        private static string GetDesktopName(IntPtr hDesk)
        {
            if (hDesk == IntPtr.Zero) return "";
            try
            {
                byte[] buf = new byte[256];
                int needed;
                if (GetUserObjectInformationW(hDesk, UOI_NAME, buf, buf.Length, out needed) && needed >= 2)
                {
                    return System.Text.Encoding.Unicode.GetString(buf, 0, Math.Min(buf.Length, needed)).TrimEnd('\0');
                }
            }
            catch { }
            return "";
        }

        /// <summary>
        /// Checks if Windows switched to the UAC Secure Desktop / Lock Screen ("Winlogon") or back to "Default".
        /// When running as SYSTEM service in Session 1, seamlessly attaches this capture thread to Winlogon so
        /// UAC prompts ("Controle de Conta de Usuário") and Lock Screen render crystal clear!
        /// </summary>
        private void SyncCaptureThreadDesktop(bool forceCheck)
        {
            int now = Environment.TickCount;
            if (!forceCheck && unchecked(now - _lastDesktopCheckTick) < 120) return;
            _lastDesktopCheckTick = now;

            IntPtr hInput = OpenInputDesktop(0, false, DESKTOP_READ_SWITCH);
            if (hInput == IntPtr.Zero) return;
            try
            {
                string name = GetDesktopName(hInput);
                if (!string.Equals(name, _attachedDesktopName, StringComparison.OrdinalIgnoreCase))
                {
                    if (SetThreadDesktop(hInput))
                    {
                        _attachedDesktopName = name;
                        bool nowSecure = !string.Equals(name, "Default", StringComparison.OrdinalIgnoreCase);
                        if (nowSecure)
                        {
                            // On Winlogon / UAC Secure Desktop: GDI BitBlt directly on Winlogon desktop is 100% reliable!
                            _onSecureDesktop = true;
                            CleanupDxgi();
                        }
                        else
                        {
                            // Returned to normal Default desktop -> resume 60 FPS GPU DXGI!
                            _onSecureDesktop = false;
                            InitDxgi();
                        }
                    }
                }
            }
            finally
            {
                CloseDesktop(hInput);
            }
        }

        /// <summary>
        /// Captures the current screen into an NV12 byte buffer (size = OutputWidth * OutputHeight * 3 / 2).
        /// Returns true if a new frame (or GDI frame) was written, false if DXGI timed out with no screen change.
        /// </summary>
        public bool CaptureNV12(byte[] nv12Out, int timeoutMs, bool forceFrame)
        {
            SyncCaptureThreadDesktop(false);

            if (UsingDxgi && !_onSecureDesktop)
            {
                int res = CaptureDxgiToBgra(timeoutMs);
                if (res == 1)
                {
                    _hasValidDesktopFrame = true;
                    CompositeCursorAndConvert(nv12Out);
                    return true;
                }
                if (res == 0)
                {
                    bool cursorMoved = HasCursorChanged();
                    if (!forceFrame && !cursorMoved) return false;

                    if (!_hasValidDesktopFrame)
                    {
                        if (CaptureGdiToBgra()) _hasValidDesktopFrame = true;
                    }
                    CompositeCursorAndConvert(nv12Out);
                    return true;
                }
                // res < 0 -> ACCESS_LOST (e.g. UAC Secure Desktop just popped up!): check desktop switch immediately!
                SyncCaptureThreadDesktop(true);
                if (!_onSecureDesktop) InitDxgi();
            }

            if (CaptureGdiToBgra()) _hasValidDesktopFrame = true;
            CompositeCursorAndConvert(nv12Out);
            return true;
        }

        private bool HasCursorChanged()
        {
            CURSORINFO ci = new CURSORINFO { cbSize = Marshal.SizeOf(typeof(CURSORINFO)) };
            if (!GetCursorInfo(ref ci)) return false;
            return ci.ptScreenPos.X != _lastCursorX || ci.ptScreenPos.Y != _lastCursorY || ci.hCursor != _lastCursorHandle;
        }

        private void CompositeCursorAndConvert(byte[] nv12Out)
        {
            if (_compositedBuffer == null || _compositedBuffer.Length != _bgraBuffer.Length)
            {
                _compositedBuffer = new byte[_bgraBuffer.Length];
            }
            Buffer.BlockCopy(_bgraBuffer, 0, _compositedBuffer, 0, _bgraBuffer.Length);
            OverlayCursorOn(_compositedBuffer);
            ConvertBgraToNv12(_compositedBuffer, ScreenWidth, ScreenHeight, _bgraStride, nv12Out, OutputWidth, OutputHeight);
        }

        // Returns 1 = captured, 0 = timeout (no change), -1 = error/access lost
        private int CaptureDxgiToBgra(int timeoutMs)
        {
            DXGI_OUTDUPL_FRAME_INFO frameInfo;
            IntPtr desktopRes = IntPtr.Zero;
            int hr = GetVTable<AcquireNextFrameDel>(_duplication, 8)(_duplication, (uint)timeoutMs, out frameInfo, out desktopRes);

            const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
            if (hr == DXGI_ERROR_WAIT_TIMEOUT) return 0;
            if (hr < 0 || desktopRes == IntPtr.Zero) return -1;

            IntPtr desktopTex = IntPtr.Zero;
            try
            {
                // Official DXGI spec: when LastPresentTime == 0 and AccumulatedFrames == 0, only pointer metadata
                // changed (common over UWP apps like Windows Settings) and desktopRes may be uninitialized/black.
                // Preserve our last valid desktop buffer instead of overwriting with black!
                if (frameInfo.LastPresentTime == 0 && frameInfo.AccumulatedFrames == 0)
                {
                    return 0;
                }

                Guid tid = IID_ID3D11Texture2D;
                hr = GetVTable<QueryInterfaceDel>(desktopRes, 0)(desktopRes, ref tid, out desktopTex);
                if (hr < 0) return -1;

                D3D11_TEXTURE2D_DESC desc;
                GetVTable<GetDescTex2DDel>(desktopTex, 10)(desktopTex, out desc);

                if (desc.Width != ScreenWidth || desc.Height != ScreenHeight || desc.Format != _stagingFormat)
                {
                    ScreenWidth = (int)desc.Width;
                    ScreenHeight = (int)desc.Height;
                    _bgraStride = ScreenWidth * 4;
                    _bgraBuffer = new byte[_bgraStride * ScreenHeight];
                    _compositedBuffer = new byte[_bgraStride * ScreenHeight];
                    SafeRelease(ref _stagingTex);
                }

                if (_stagingTex == IntPtr.Zero)
                {
                    var stDesc = new D3D11_TEXTURE2D_DESC
                    {
                        Width = desc.Width,
                        Height = desc.Height,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = desc.Format,
                        SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                        Usage = 3, // D3D11_USAGE_STAGING
                        BindFlags = 0,
                        CPUAccessFlags = 0x20000, // D3D11_CPU_ACCESS_READ
                        MiscFlags = 0
                    };
                    hr = GetVTable<CreateTexture2DDel>(_device, 5)(_device, ref stDesc, IntPtr.Zero, out _stagingTex);
                    if (hr < 0) return -1;
                    _stagingFormat = desc.Format;
                }

                GetVTable<CopyResourceDel>(_context, 47)(_context, _stagingTex, desktopTex);

                D3D11_MAPPED_SUBRESOURCE mapped;
                hr = GetVTable<MapDel>(_context, 14)(_context, _stagingTex, 0, 1, 0, out mapped); // D3D11_MAP_READ = 1
                if (hr < 0) return -1;

                try
                {
                    byte* srcBase = (byte*)mapped.pData;
                    int srcPitch = (int)mapped.RowPitch;
                    int rowBytes = ScreenWidth * 4;
                    fixed (byte* dstBase = _bgraBuffer)
                    {
                        if (srcPitch == rowBytes)
                        {
                            Buffer.MemoryCopy(srcBase, dstBase, _bgraBuffer.Length, (long)rowBytes * ScreenHeight);
                        }
                        else
                        {
                            for (int y = 0; y < ScreenHeight; y++)
                            {
                                Buffer.MemoryCopy(srcBase + (long)y * srcPitch, dstBase + (long)y * rowBytes, rowBytes, rowBytes);
                            }
                        }
                    }
                }
                finally
                {
                    GetVTable<UnmapDel>(_context, 15)(_context, _stagingTex, 0);
                }
                return 1;
            }
            finally
            {
                SafeRelease(ref desktopTex);
                SafeRelease(ref desktopRes);
                try { GetVTable<ReleaseFrameDel>(_duplication, 14)(_duplication); } catch { }
            }
        }

        private bool CaptureGdiToBgra()
        {
            try
            {
                if (_gdiBitmap == null || _gdiBitmap.Width != ScreenWidth || _gdiBitmap.Height != ScreenHeight)
                {
                    if (_gdiGraphics != null) _gdiGraphics.Dispose();
                    if (_gdiBitmap != null) _gdiBitmap.Dispose();
                    _gdiBitmap = new Bitmap(ScreenWidth, ScreenHeight, PixelFormat.Format32bppArgb);
                    _gdiGraphics = Graphics.FromImage(_gdiBitmap);
                }
                // Use native Win32 BitBlt with SRCCOPY | CAPTUREBLT (captures layered & UWP windows without .NET CopyFromScreen enum error!)
                bool bltOk = false;
                IntPtr dstHdc = _gdiGraphics.GetHdc();
                IntPtr srcHdc = GetDC(IntPtr.Zero);
                try
                {
                    if (srcHdc != IntPtr.Zero)
                    {
                        bltOk = BitBlt(dstHdc, 0, 0, ScreenWidth, ScreenHeight, srcHdc, 0, 0, SRCCOPY | CAPTUREBLT);
                        if (!bltOk)
                        {
                            bltOk = BitBlt(dstHdc, 0, 0, ScreenWidth, ScreenHeight, srcHdc, 0, 0, SRCCOPY);
                        }
                    }
                }
                finally
                {
                    if (srcHdc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, srcHdc);
                    _gdiGraphics.ReleaseHdc(dstHdc);
                }
                if (!bltOk) return false;

                var data = _gdiBitmap.LockBits(new Rectangle(0, 0, ScreenWidth, ScreenHeight), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int rowBytes = ScreenWidth * 4;
                    fixed (byte* dstBase = _bgraBuffer)
                    {
                        byte* srcBase = (byte*)data.Scan0;
                        for (int y = 0; y < ScreenHeight; y++)
                        {
                            Buffer.MemoryCopy(srcBase + (long)y * data.Stride, dstBase + (long)y * rowBytes, rowBytes, rowBytes);
                        }
                    }
                }
                finally
                {
                    _gdiBitmap.UnlockBits(data);
                }
                return true;
            }
            catch
            {
                // Desktop locked / UAC secure desktop / session switch — keep previous frame safely
                return false;
            }
        }

        private void OverlayCursorOn(byte[] targetBgra)
        {
            CURSORINFO ci = new CURSORINFO { cbSize = Marshal.SizeOf(typeof(CURSORINFO)) };
            if (!GetCursorInfo(ref ci) || (ci.flags & 1) == 0 || ci.hCursor == IntPtr.Zero) return;

            _lastCursorX = ci.ptScreenPos.X;
            _lastCursorY = ci.ptScreenPos.Y;
            if (ScreenWidth > 1 && ScreenHeight > 1)
            {
                int cx = Math.Max(0, Math.Min(ScreenWidth - 1, _lastCursorX));
                int cy = Math.Max(0, Math.Min(ScreenHeight - 1, _lastCursorY));
                LastCursorNormX = (ushort)((long)cx * 65535L / (ScreenWidth - 1));
                LastCursorNormY = (ushort)((long)cy * 65535L / (ScreenHeight - 1));
            }

            if (ci.hCursor != _lastCursorHandle)
            {
                UpdateCachedCursor(ci.hCursor);
                _lastCursorHandle = ci.hCursor;
            }
            if (_cursorPixels == null || _cursorW <= 0 || _cursorH <= 0) return;

            int dstX0 = ci.ptScreenPos.X - _cursorHotX;
            int dstY0 = ci.ptScreenPos.Y - _cursorHotY;

            fixed (byte* dstBuf = targetBgra)
            fixed (byte* curBuf = _cursorPixels)
            {
                for (int cy = 0; cy < _cursorH; cy++)
                {
                    int dy = dstY0 + cy;
                    if (dy < 0 || dy >= ScreenHeight) continue;
                    int dstRow = dy * _bgraStride;
                    int curRow = cy * _cursorW * 4;
                    for (int cx = 0; cx < _cursorW; cx++)
                    {
                        int dx = dstX0 + cx;
                        if (dx < 0 || dx >= ScreenWidth) continue;
                        byte* sp = curBuf + curRow + cx * 4;
                        byte a = sp[3];
                        if (a == 0) continue;
                        byte* dp = dstBuf + dstRow + dx * 4;
                        if (a == 255)
                        {
                            dp[0] = sp[0];
                            dp[1] = sp[1];
                            dp[2] = sp[2];
                        }
                        else
                        {
                            int inv = 255 - a;
                            dp[0] = (byte)((sp[0] * a + dp[0] * inv) >> 8);
                            dp[1] = (byte)((sp[1] * a + dp[1] * inv) >> 8);
                            dp[2] = (byte)((sp[2] * a + dp[2] * inv) >> 8);
                        }
                    }
                }
            }
        }

        private void UpdateCachedCursor(IntPtr hCursor)
        {
            _cursorPixels = null;
            IntPtr hCopy = CopyIcon(hCursor);
            if (hCopy == IntPtr.Zero) return;
            try
            {
                ICONINFO ii;
                if (!GetIconInfo(hCopy, out ii)) return;
                _cursorHotX = ii.xHotspot;
                _cursorHotY = ii.yHotspot;
                if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
                if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);

                int cw = 32, ch = 32;
                using (var bmp = new Bitmap(cw, ch, PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.Clear(Color.Transparent);
                        IntPtr hdc = g.GetHdc();
                        try { DrawIconEx(hdc, 0, 0, hCopy, cw, ch, 0, IntPtr.Zero, 3); } // DI_NORMAL = 3
                        finally { g.ReleaseHdc(hdc); }
                    }
                    var data = bmp.LockBits(new Rectangle(0, 0, cw, ch), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        byte[] px = new byte[cw * ch * 4];
                        Marshal.Copy(data.Scan0, px, 0, px.Length);
                        // Handle monochrome XOR cursors (like I-beam) that draw black with alpha=0
                        bool hasAlpha = false;
                        for (int i = 3; i < px.Length; i += 4) if (px[i] != 0) { hasAlpha = true; break; }
                        if (!hasAlpha)
                        {
                            // Draw on white & black to recover monochrome mask
                            using (var bmpW = new Bitmap(cw, ch, PixelFormat.Format32bppArgb))
                            {
                                using (var gW = Graphics.FromImage(bmpW))
                                {
                                    gW.Clear(Color.White);
                                    IntPtr hdc = gW.GetHdc();
                                    try { DrawIconEx(hdc, 0, 0, hCopy, cw, ch, 0, IntPtr.Zero, 3); }
                                    finally { gW.ReleaseHdc(hdc); }
                                }
                                var dW = bmpW.LockBits(new Rectangle(0, 0, cw, ch), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                                try
                                {
                                    byte[] pw = new byte[cw * ch * 4];
                                    Marshal.Copy(dW.Scan0, pw, 0, pw.Length);
                                    for (int i = 0; i < px.Length; i += 4)
                                    {
                                        if (pw[i] < 200 || pw[i + 1] < 200 || pw[i + 2] < 200)
                                        {
                                            px[i] = 20; px[i + 1] = 20; px[i + 2] = 20; px[i + 3] = 255;
                                        }
                                        else
                                        {
                                            px[i + 3] = 0;
                                        }
                                    }
                                }
                                finally { bmpW.UnlockBits(dW); }
                            }
                        }
                        _cursorPixels = px;
                        _cursorW = cw;
                        _cursorH = ch;
                    }
                    finally
                    {
                        bmp.UnlockBits(data);
                    }
                }
            }
            catch { }
            finally
            {
                DestroyIcon(hCopy);
            }
        }

        // Fast BT.601 BGRA -> NV12 converter with optional nearest-neighbor downscaling
        private static void ConvertBgraToNv12(byte[] srcBgra, int srcW, int srcH, int srcStride, byte[] dstNv12, int dstW, int dstH)
        {
            int yPlaneSize = dstW * dstH;
            fixed (byte* srcBase = srcBgra)
            fixed (byte* dstBase = dstNv12)
            {
                byte* yDst = dstBase;
                byte* uvDst = dstBase + yPlaneSize;

                if (srcW == dstW && srcH == dstH)
                {
                    // Fast 1:1 path (2x2 block at a time for Y + interleaved UV)
                    for (int y = 0; y < dstH; y += 2)
                    {
                        byte* row0 = srcBase + (long)y * srcStride;
                        byte* row1 = row0 + srcStride;
                        byte* yOut0 = yDst + (long)y * dstW;
                        byte* yOut1 = yOut0 + dstW;
                        byte* uvOut = uvDst + (long)(y >> 1) * dstW;

                        for (int x = 0; x < dstW; x += 2)
                        {
                            byte* p00 = row0 + (x << 2);
                            byte* p01 = p00 + 4;
                            byte* p10 = row1 + (x << 2);
                            byte* p11 = p10 + 4;

                            int b0 = p00[0], g0 = p00[1], r0 = p00[2];
                            int b1 = p01[0], g1 = p01[1], r1 = p01[2];
                            int b2 = p10[0], g2 = p10[1], r2 = p10[2];
                            int b3 = p11[0], g3 = p11[1], r3 = p11[2];

                            yOut0[x] = (byte)(((66 * r0 + 129 * g0 + 25 * b0 + 128) >> 8) + 16);
                            yOut0[x + 1] = (byte)(((66 * r1 + 129 * g1 + 25 * b1 + 128) >> 8) + 16);
                            yOut1[x] = (byte)(((66 * r2 + 129 * g2 + 25 * b2 + 128) >> 8) + 16);
                            yOut1[x + 1] = (byte)(((66 * r3 + 129 * g3 + 25 * b3 + 128) >> 8) + 16);

                            int rAvg = (r0 + r1 + r2 + r3) >> 2;
                            int gAvg = (g0 + g1 + g2 + g3) >> 2;
                            int bAvg = (b0 + b1 + b2 + b3) >> 2;

                            uvOut[x] = (byte)(((-38 * rAvg - 74 * gAvg + 112 * bAvg + 128) >> 8) + 128);
                            uvOut[x + 1] = (byte)(((112 * rAvg - 94 * gAvg - 18 * bAvg + 128) >> 8) + 128);
                        }
                    }
                }
                else
                {
                    // Fast scaled path using 16.16 fixed-point
                    int stepX = (srcW << 16) / dstW;
                    int stepY = (srcH << 16) / dstH;
                    int syFixed = 0;

                    for (int y = 0; y < dstH; y += 2)
                    {
                        int sy0 = syFixed >> 16;
                        int sy1 = (syFixed + stepY) >> 16;
                        if (sy1 >= srcH) sy1 = srcH - 1;
                        syFixed += stepY << 1;

                        byte* row0 = srcBase + (long)sy0 * srcStride;
                        byte* row1 = srcBase + (long)sy1 * srcStride;
                        byte* yOut0 = yDst + (long)y * dstW;
                        byte* yOut1 = yOut0 + dstW;
                        byte* uvOut = uvDst + (long)(y >> 1) * dstW;

                        int sxFixed = 0;
                        for (int x = 0; x < dstW; x += 2)
                        {
                            int sx0 = sxFixed >> 16;
                            int sx1 = (sxFixed + stepX) >> 16;
                            if (sx1 >= srcW) sx1 = srcW - 1;
                            sxFixed += stepX << 1;

                            byte* p00 = row0 + (sx0 << 2);
                            byte* p01 = row0 + (sx1 << 2);
                            byte* p10 = row1 + (sx0 << 2);
                            byte* p11 = row1 + (sx1 << 2);

                            int b0 = p00[0], g0 = p00[1], r0 = p00[2];
                            int b1 = p01[0], g1 = p01[1], r1 = p01[2];
                            int b2 = p10[0], g2 = p10[1], r2 = p10[2];
                            int b3 = p11[0], g3 = p11[1], r3 = p11[2];

                            yOut0[x] = (byte)(((66 * r0 + 129 * g0 + 25 * b0 + 128) >> 8) + 16);
                            yOut0[x + 1] = (byte)(((66 * r1 + 129 * g1 + 25 * b1 + 128) >> 8) + 16);
                            yOut1[x] = (byte)(((66 * r2 + 129 * g2 + 25 * b2 + 128) >> 8) + 16);
                            yOut1[x + 1] = (byte)(((66 * r3 + 129 * g3 + 25 * b3 + 128) >> 8) + 16);

                            int rAvg = (r0 + r1 + r2 + r3) >> 2;
                            int gAvg = (g0 + g1 + g2 + g3) >> 2;
                            int bAvg = (b0 + b1 + b2 + b3) >> 2;

                            uvOut[x] = (byte)(((-38 * rAvg - 74 * gAvg + 112 * bAvg + 128) >> 8) + 128);
                            uvOut[x + 1] = (byte)(((112 * rAvg - 94 * gAvg - 18 * bAvg + 128) >> 8) + 128);
                        }
                    }
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CleanupDxgi();
            if (_gdiGraphics != null) { _gdiGraphics.Dispose(); _gdiGraphics = null; }
            if (_gdiBitmap != null) { _gdiBitmap.Dispose(); _gdiBitmap = null; }
        }
    }
}
