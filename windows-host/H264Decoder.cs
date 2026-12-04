using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ZeroDeskHost
{
    /// <summary>
    /// Native Windows Media Foundation H.264 Decoder MFT (zero external DLLs, low-latency mode).
    /// Decodes Annex B H.264 frames (from Android MediaCodec or Windows QSV) into a BGRA32 Bitmap.
    /// </summary>
    public unsafe class H264Decoder : IDisposable
    {
        public int DecodedWidth { get; private set; }
        public int DecodedHeight { get; private set; }

        private IntPtr _mft = IntPtr.Zero;
        private IntPtr _codecApi = IntPtr.Zero;
        private ICodecAPI _codecApiObj;
        private bool _mftProvidesSamples;
        private uint _outputBufferSize;
        private int _stride;
        private bool _gotKeyframe;
        private bool _disposed;
        private long _pts;

        private static readonly Guid CLSID_CMSH264DecoderMFT = new Guid("62CE7E72-4C71-4D20-B15D-452831A87D9D");
        private static readonly Guid IID_IMFTransform = new Guid("bf94c121-5b05-4e6f-8000-ba598961414d");
        private static readonly Guid IID_ICodecAPI = new Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
        private static readonly Guid CODECAPI_AVLowLatencyMode = new Guid("9c27891a-ed7a-40e1-88e8-b22727a024ee");

        private static readonly Guid MFMediaType_Video = new Guid("73646976-0000-0010-8000-00aa00389b71");
        private static readonly Guid MFVideoFormat_H264 = new Guid("34363248-0000-0010-8000-00aa00389b71");
        private static readonly Guid MFVideoFormat_NV12 = new Guid("3231564e-0000-0010-8000-00aa00389b71");

        private static readonly Guid MF_MT_MAJOR_TYPE = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        private static readonly Guid MF_MT_SUBTYPE = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        private static readonly Guid MF_MT_FRAME_SIZE = new Guid("1652c33d-d6b2-4012-b834-72030849a37d");
        private static readonly Guid MF_MT_DEFAULT_STRIDE = new Guid("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
        private static readonly Guid MF_MT_MINIMUM_DISPLAY_APERTURE = new Guid("d7388766-18fe-48c6-a177-ee894867c8c4");
        private static readonly Guid MF_MT_INTERLACE_MODE = new Guid("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");

        [StructLayout(LayoutKind.Sequential)]
        private struct MFVideoArea { public short oxF, oxV, oyF, oyV; public int w, h; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MFT_OUTPUT_STREAM_INFO { public uint dwFlags, cbSize, cbAlignment; }
        [StructLayout(LayoutKind.Sequential)]
        private struct MFT_OUTPUT_DATA_BUFFER { public uint dwStreamID; public IntPtr pSample; public uint dwStatus; public IntPtr pEvents; }

        [DllImport("ole32.dll")]
        private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint clsCtx, ref Guid iid, out IntPtr ppv);
        [DllImport("mfplat.dll")]
        private static extern int MFStartup(int version, int flags);
        [DllImport("mfplat.dll")]
        private static extern int MFCreateMediaType(out IntPtr ppType);
        [DllImport("mfplat.dll")]
        private static extern int MFCreateSample(out IntPtr ppSample);
        [DllImport("mfplat.dll")]
        private static extern int MFCreateMemoryBuffer(uint maxLen, out IntPtr ppBuf);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int QI(IntPtr p, ref Guid g, out IntPtr o);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetU32(IntPtr p, ref Guid k, out uint v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetU64(IntPtr p, ref Guid k, out ulong v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetGuid(IntPtr p, ref Guid k, out Guid v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetBlob(IntPtr p, ref Guid k, [Out] byte[] buf, uint bufSz, out uint blobSz);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetAttrs(IntPtr p, out IntPtr a);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int SetU32(IntPtr p, ref Guid k, uint v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int SetU64(IntPtr p, ref Guid k, ulong v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int SetGuid(IntPtr p, ref Guid k, ref Guid v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetOutInfo(IntPtr p, uint id, out MFT_OUTPUT_STREAM_INFO i);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetOutAvailType(IntPtr p, uint id, uint idx, out IntPtr ppT);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int SetType(IntPtr p, uint id, IntPtr t, uint f);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int ProcMsg(IntPtr p, uint m, IntPtr param);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int ProcIn(IntPtr p, uint id, IntPtr s, uint f);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int ProcOut(IntPtr p, uint f, uint c, ref MFT_OUTPUT_DATA_BUFFER b, out uint st);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int SetTime(IntPtr p, long t);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int AddBuf(IntPtr p, IntPtr b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int ToContig(IntPtr p, out IntPtr b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int LockBuf(IntPtr p, out IntPtr d, out uint maxL, out uint curL);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int UnlockBuf(IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int SetLen(IntPtr p, uint l);

        [ComImport, Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ICodecAPI
        {
            [PreserveSig] int IsSupported(ref Guid Api);
            [PreserveSig] int IsModifiable(ref Guid Api);
            [PreserveSig] int GetParameterRange(ref Guid Api, out object ValueMin, out object ValueMax, out object SteppingDelta);
            [PreserveSig] int GetParameterValues(ref Guid Api, out IntPtr Values, out uint ValuesCount);
            [PreserveSig] int GetDefaultValue(ref Guid Api, out object Value);
            [PreserveSig] int GetValue(ref Guid Api, out object Value);
            [PreserveSig] int SetValue(ref Guid Api, [In] ref object Value);
        }

        private static T VT<T>(IntPtr p, int slot) where T : class
        {
            return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(p), slot * IntPtr.Size), typeof(T)) as T;
        }

        private static void SafeRelease(ref IntPtr p)
        {
            if (p != IntPtr.Zero) { Marshal.Release(p); p = IntPtr.Zero; }
        }

        public H264Decoder(int initWidth = 720, int initHeight = 1280)
        {
            MFStartup(0x00020070, 0);
            DecodedWidth = initWidth > 0 ? initWidth : 720;
            DecodedHeight = initHeight > 0 ? initHeight : 1280;
            _stride = DecodedWidth;

            Guid clsid = CLSID_CMSH264DecoderMFT;
            Guid iid = IID_IMFTransform;
            int hr = CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out _mft);
            if (hr < 0 || _mft == IntPtr.Zero)
                throw new InvalidOperationException("Falha ao criar MS H.264 Decoder MFT (0x" + hr.ToString("X") + ")");

            // Enable low-latency decoding (0 frame reorder delay!) via IMFAttributes (required by MS H.264 Decoder MFT)
            IntPtr mftAttrs = IntPtr.Zero;
            if (VT<GetAttrs>(_mft, 8)(_mft, out mftAttrs) == 0 && mftAttrs != IntPtr.Zero)
            {
                try
                {
                    Guid gLow = CODECAPI_AVLowLatencyMode;
                    VT<SetU32>(mftAttrs, 21)(mftAttrs, ref gLow, 1);
                }
                finally { SafeRelease(ref mftAttrs); }
            }

            ConfigureTypes(DecodedWidth, DecodedHeight);
            VT<ProcMsg>(_mft, 23)(_mft, 0x10000000, IntPtr.Zero); // BEGIN_STREAMING
            VT<ProcMsg>(_mft, 23)(_mft, 0x10000003, IntPtr.Zero); // START_OF_STREAM
        }

        private void ConfigureTypes(int w, int h)
        {
            IntPtr inType = IntPtr.Zero;
            try
            {
                MFCreateMediaType(out inType);
                Guid kMaj = MF_MT_MAJOR_TYPE, vMaj = MFMediaType_Video;
                Guid kSub = MF_MT_SUBTYPE, vSub = MFVideoFormat_H264;
                VT<SetGuid>(inType, 24)(inType, ref kMaj, ref vMaj);
                VT<SetGuid>(inType, 24)(inType, ref kSub, ref vSub);
                VT<SetType>(_mft, 15)(_mft, 0, inType, 0);
            }
            finally { SafeRelease(ref inType); }

            SelectNv12OutputType();
        }

        private int _codedHeight;

        private bool SelectNv12OutputType()
        {
            for (uint idx = 0; idx < 16; idx++)
            {
                IntPtr t = IntPtr.Zero;
                int hr = VT<GetOutAvailType>(_mft, 14)(_mft, 0, idx, out t);
                if (hr < 0 || t == IntPtr.Zero) break;
                try
                {
                    Guid kSub = MF_MT_SUBTYPE, sub;
                    if (VT<GetGuid>(t, 10)(t, ref kSub, out sub) == 0 && sub == MFVideoFormat_NV12)
                    {
                        if (VT<SetType>(_mft, 16)(_mft, 0, t, 0) == 0)
                        {
                            Guid kSz = MF_MT_FRAME_SIZE;
                            ulong packed;
                            int codedW = DecodedWidth, codedH = DecodedHeight;
                            if (VT<GetU64>(t, 8)(t, ref kSz, out packed) == 0)
                            {
                                int nw = (int)(packed >> 32);
                                int nh = (int)(packed & 0xFFFFFFFFUL);
                                if (nw > 0 && nh > 0) { codedW = nw; codedH = nh; }
                            }
                            _codedHeight = codedH;
                            DecodedWidth = codedW;
                            DecodedHeight = codedH;

                            // Check crop aperture (e.g. 1366x768 inside 1376x768, or 540x960 inside 544x960)
                            byte[] areaBlob = new byte[16];
                            uint blobSz;
                            Guid kAp = MF_MT_MINIMUM_DISPLAY_APERTURE;
                            if (VT<GetBlob>(t, 15)(t, ref kAp, areaBlob, 16, out blobSz) == 0 && blobSz >= 16)
                            {
                                int aw = BitConverter.ToInt32(areaBlob, 8);
                                int ah = BitConverter.ToInt32(areaBlob, 12);
                                if (aw > 0 && aw <= codedW && ah > 0 && ah <= codedH)
                                {
                                    DecodedWidth = aw;
                                    DecodedHeight = ah;
                                }
                            }

                            Guid kStride = MF_MT_DEFAULT_STRIDE;
                            uint stVal;
                            if (VT<GetU32>(t, 7)(t, ref kStride, out stVal) == 0 && stVal > 0 && stVal < 16384)
                                _stride = (int)stVal;
                            else
                                _stride = codedW;

                            MFT_OUTPUT_STREAM_INFO osi;
                            if (VT<GetOutInfo>(_mft, 7)(_mft, 0, out osi) == 0)
                            {
                                _mftProvidesSamples = (osi.dwFlags & 0x300) != 0;
                                _outputBufferSize = osi.cbSize > 0 ? osi.cbSize : (uint)(_stride * _codedHeight * 3 / 2);
                            }
                            return true;
                        }
                    }
                }
                finally { SafeRelease(ref t); }
            }
            return false;
        }

        /// <summary>
        /// Decodes one Annex B H.264 frame into a fresh BGRA32 Bitmap (caller disposes), or null if buffering/waiting for keyframe.
        /// </summary>
        public Bitmap DecodeFrame(byte[] h264Data, bool isKeyframe)
        {
            if (_disposed || _mft == IntPtr.Zero || h264Data == null || h264Data.Length == 0) return null;
            if (!_gotKeyframe)
            {
                if (!isKeyframe) return null;
                _gotKeyframe = true;
            }

            IntPtr sample = IntPtr.Zero;
            IntPtr buf = IntPtr.Zero;
            try
            {
                if (MFCreateSample(out sample) < 0) return null;
                if (MFCreateMemoryBuffer((uint)h264Data.Length, out buf) < 0) return null;

                IntPtr pData; uint maxL, curL;
                if (VT<LockBuf>(buf, 3)(buf, out pData, out maxL, out curL) < 0) return null;
                Marshal.Copy(h264Data, 0, pData, h264Data.Length);
                VT<UnlockBuf>(buf, 4)(buf);
                VT<SetLen>(buf, 6)(buf, (uint)h264Data.Length);

                VT<AddBuf>(sample, 42)(sample, buf);
                VT<SetTime>(sample, 36)(sample, _pts);
                VT<SetTime>(sample, 38)(sample, 166666L);
                _pts += 166666L;

                int hr = VT<ProcIn>(_mft, 24)(_mft, 0, sample, 0);
                if (hr < 0) return null;

                return PullDecodedBitmap();
            }
            finally
            {
                SafeRelease(ref buf);
                SafeRelease(ref sample);
            }
        }

        private Bitmap PullDecodedBitmap()
        {
            const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
            const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);

            Bitmap latest = null;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                IntPtr allocSample = IntPtr.Zero;
                IntPtr allocBuf = IntPtr.Zero;
                var ob = new MFT_OUTPUT_DATA_BUFFER { dwStreamID = 0 };
                try
                {
                    if (!_mftProvidesSamples)
                    {
                        uint sz = _outputBufferSize > 0 ? _outputBufferSize : (uint)(DecodedWidth * DecodedHeight * 2);
                        MFCreateSample(out allocSample);
                        MFCreateMemoryBuffer(sz, out allocBuf);
                        VT<AddBuf>(allocSample, 42)(allocSample, allocBuf);
                        ob.pSample = allocSample;
                    }

                    uint status;
                    int hr = VT<ProcOut>(_mft, 25)(_mft, 0, 1, ref ob, out status);
                    if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
                    {
                        SelectNv12OutputType();
                        if (ob.pEvents != IntPtr.Zero) Marshal.Release(ob.pEvents);
                        continue;
                    }
                    if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT || hr < 0 || ob.pSample == IntPtr.Zero)
                    {
                        break;
                    }

                    IntPtr contig = IntPtr.Zero;
                    try
                    {
                        if (VT<ToContig>(ob.pSample, 41)(ob.pSample, out contig) == 0 && contig != IntPtr.Zero)
                        {
                            IntPtr pNv12; uint maxL, curL;
                            if (VT<LockBuf>(contig, 3)(contig, out pNv12, out maxL, out curL) == 0 && curL >= (uint)(_stride * DecodedHeight))
                            {
                                try
                                {
                                    if (latest != null) latest.Dispose();
                                    int uvH = _codedHeight > 0 ? _codedHeight : DecodedHeight;
                                    latest = ConvertNv12ToBitmap((byte*)pNv12, DecodedWidth, DecodedHeight, _stride, uvH);
                                }
                                finally { VT<UnlockBuf>(contig, 4)(contig); }
                            }
                        }
                    }
                    finally
                    {
                        SafeRelease(ref contig);
                        if (_mftProvidesSamples && ob.pSample != IntPtr.Zero) Marshal.Release(ob.pSample);
                        if (ob.pEvents != IntPtr.Zero) Marshal.Release(ob.pEvents);
                    }
                }
                finally
                {
                    SafeRelease(ref allocBuf);
                    SafeRelease(ref allocSample);
                }
            }
            return latest;
        }

        private static Bitmap ConvertNv12ToBitmap(byte* nv12, int w, int h, int stride, int uvHeight)
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                byte* yPlane = nv12;
                byte* uvPlane = nv12 + (long)stride * uvHeight;
                byte* dstBase = (byte*)data.Scan0;
                int dstStride = data.Stride;

                for (int y = 0; y < h; y++)
                {
                    byte* yRow = yPlane + (long)y * stride;
                    byte* uvRow = uvPlane + (long)(y >> 1) * stride;
                    byte* dst = dstBase + (long)y * dstStride;
                    for (int x = 0; x < w; x++)
                    {
                        int c = yRow[x] - 16;
                        if (c < 0) c = 0;
                        int uvIdx = x & ~1;
                        int d = uvRow[uvIdx] - 128;
                        int e = uvRow[uvIdx + 1] - 128;

                        int r = (298 * c + 409 * e + 128) >> 8;
                        int g = (298 * c - 100 * d - 208 * e + 128) >> 8;
                        int b = (298 * c + 516 * d + 128) >> 8;

                        if (r < 0) r = 0; else if (r > 255) r = 255;
                        if (g < 0) g = 0; else if (g > 255) g = 255;
                        if (b < 0) b = 0; else if (b > 255) b = 255;

                        int p = x << 2;
                        dst[p] = (byte)b;
                        dst[p + 1] = (byte)g;
                        dst[p + 2] = (byte)r;
                        dst[p + 3] = 255;
                    }
                }
            }
            finally { bmp.UnlockBits(data); }
            return bmp;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_codecApiObj != null) { try { Marshal.ReleaseComObject(_codecApiObj); } catch { } _codecApiObj = null; }
            SafeRelease(ref _codecApi);
            SafeRelease(ref _mft);
        }
    }
}
