using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace ZeroDeskHost
{
    public class EncodedFrame
    {
        public byte[] Data;
        public bool IsKeyframe;
        public long TimestampHns;
    }

    public unsafe class H264Encoder : IDisposable
    {
        public string EncoderName { get; private set; }
        public bool IsHardware { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }
        public int Fps { get; private set; }
        public int BitrateBps { get; private set; }
        public byte[] CachedSpsPps { get; private set; }

        private IntPtr _mft = IntPtr.Zero;
        private IntPtr _eventGen = IntPtr.Zero;
        private IntPtr _codecApi = IntPtr.Zero;
        private IntPtr _activate = IntPtr.Zero;
        private bool _isAsync;
        private bool _mftProvidesSamples;
        private uint _outputBufferSize;
        private uint _inputStreamId;
        private uint _outputStreamId;
        private long _frameIndex;
        private bool _disposed;
        private bool _needInputPending;

        // Media Foundation GUIDs
        private static readonly Guid MFT_CATEGORY_VIDEO_ENCODER = new Guid("f79eac7d-e545-4387-bdee-d647d7bde42a");
        private static readonly Guid MFMediaType_Video = new Guid("73646976-0000-0010-8000-00aa00389b71");
        private static readonly Guid MFVideoFormat_H264 = new Guid("34363248-0000-0010-8000-00aa00389b71");
        private static readonly Guid MFVideoFormat_NV12 = new Guid("3231564e-0000-0010-8000-00aa00389b71");

        private static readonly Guid MF_MT_MAJOR_TYPE = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        private static readonly Guid MF_MT_SUBTYPE = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        private static readonly Guid MF_MT_AVG_BITRATE = new Guid("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
        private static readonly Guid MF_MT_INTERLACE_MODE = new Guid("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
        private static readonly Guid MF_MT_FRAME_SIZE = new Guid("1652c33d-d6b2-4012-b834-72030849a37d");
        private static readonly Guid MF_MT_FRAME_RATE = new Guid("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
        private static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new Guid("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
        private static readonly Guid MF_MT_MPEG2_PROFILE = new Guid("ad76a80b-2d5c-4e0b-b375-64e520137036");

        private static readonly Guid MFT_FRIENDLY_NAME_Attribute = new Guid("314ffbae-5b41-4c95-9c19-4e7d586face3");
        private static readonly Guid MF_TRANSFORM_FLAGS_Attribute = new Guid("9359bb7e-6275-46c4-a025-1c01e45f1a86");
        private static readonly Guid MF_TRANSFORM_ASYNC = new Guid("f81a699a-649a-497d-8c73-29f8fed6ad7a");
        private static readonly Guid MF_TRANSFORM_ASYNC_UNLOCK = new Guid("e5666d6b-3422-4eb6-a421-da7db1f8e207");

        private static readonly Guid IID_IMFTransform = new Guid("bf94c121-5b05-4e6f-8000-ba598961414d");
        private static readonly Guid IID_IMFMediaEventGenerator = new Guid("2cd0bd52-bcd5-4b89-b62c-eadc0c031e7d");
        private static readonly Guid IID_ICodecAPI = new Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");

        // ICodecAPI GUIDs
        private static readonly Guid CODECAPI_AVLowLatencyMode = new Guid("9c27891a-ed7a-40e1-88e8-b22727a024ee");
        private static readonly Guid CODECAPI_AVEncCommonRateControlMode = new Guid("1c0608e9-370c-4710-8a58-cb6181c42423");
        private static readonly Guid CODECAPI_AVEncCommonMeanBitRate = new Guid("f7222374-2144-4815-b550-a37f8e12ee52");
        private static readonly Guid CODECAPI_AVEncCommonQualityVsSpeed = new Guid("98332df8-03cd-476b-89fa-3f9e442dec9f");
        private static readonly Guid CODECAPI_AVEncMPVGOPSize = new Guid("95f31b26-95a4-41aa-9303-246a7fc6eef1");
        private static readonly Guid CODECAPI_AVEncMPVDefaultBPictureCount = new Guid("8d390aac-dc5c-4200-b57f-814d04babab2");
        private static readonly Guid CODECAPI_AVEncVideoForceKeyFrame = new Guid("398c1b98-8353-475a-9ef2-8f265d260345");
        private static readonly Guid MFSampleExtension_CleanPoint = new Guid("9cdf01d8-a0f0-43ba-b077-eaa06cbd728a");

        [StructLayout(LayoutKind.Sequential)]
        private struct MFT_REGISTER_TYPE_INFO
        {
            public Guid guidMajorType;
            public Guid guidSubtype;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MFT_INPUT_STREAM_INFO
        {
            public long hnsMaxLatency;
            public uint dwFlags;
            public uint cbSize;
            public uint cbMaxLookahead;
            public uint cbAlignment;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MFT_OUTPUT_STREAM_INFO
        {
            public uint dwFlags;
            public uint cbSize;
            public uint cbAlignment;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MFT_OUTPUT_DATA_BUFFER
        {
            public uint dwStreamID;
            public IntPtr pSample;
            public uint dwStatus;
            public IntPtr pEvents;
        }

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFStartup(int version, int flags);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFTEnumEx(Guid guidCategory, uint Flags, IntPtr pInputType, ref MFT_REGISTER_TYPE_INFO pOutputType, out IntPtr pppMFTActivate, out uint pcMFTActivate);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateMediaType(out IntPtr ppMFType);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateSample(out IntPtr ppIMFSample);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IntPtr ppBuffer);

        // VTable delegates
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int QueryInterfaceDel(IntPtr p, ref Guid riid, out IntPtr ppv);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetUINT32Del(IntPtr p, ref Guid key, out uint val);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetStringLenDel(IntPtr p, ref Guid key, out uint len);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetStringDel(IntPtr p, ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder sb, uint bufSize, out uint len);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetUINT32Del(IntPtr p, ref Guid key, uint val);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetUINT64Del(IntPtr p, ref Guid key, ulong val);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetGUIDDel(IntPtr p, ref Guid key, ref Guid val);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ActivateObjectDel(IntPtr p, ref Guid riid, out IntPtr ppv);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ShutdownObjectDel(IntPtr p);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetStreamIDsDel(IntPtr p, uint inSize, [Out] uint[] inIds, uint outSize, [Out] uint[] outIds);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetOutputStreamInfoDel(IntPtr p, uint outId, out MFT_OUTPUT_STREAM_INFO info);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetAttributesDel(IntPtr p, out IntPtr ppAttrs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetOutputAvailableTypeDel(IntPtr p, uint id, uint idx, out IntPtr ppType);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetInputTypeDel(IntPtr p, uint id, IntPtr type, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetOutputTypeDel(IntPtr p, uint id, IntPtr type, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ProcessMessageDel(IntPtr p, uint msg, IntPtr param);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ProcessInputDel(IntPtr p, uint id, IntPtr sample, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ProcessOutputDel(IntPtr p, uint flags, uint count, ref MFT_OUTPUT_DATA_BUFFER outBuf, out uint status);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetEventDel(IntPtr p, uint flags, out IntPtr ppEvent);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int EventGetTypeDel(IntPtr p, out uint met);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetSampleTimeDel(IntPtr p, long time);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetSampleDurationDel(IntPtr p, long dur);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int AddBufferDel(IntPtr p, IntPtr buf);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ConvertToContiguousBufferDel(IntPtr p, out IntPtr ppBuf);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int LockBufDel(IntPtr p, out IntPtr ppData, out uint maxLen, out uint curLen);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int UnlockBufDel(IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetCurrentLenDel(IntPtr p, uint len);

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

        private ICodecAPI _codecApiObj;

        private static T VT<T>(IntPtr p, int slot) where T : class
        {
            IntPtr vt = Marshal.ReadIntPtr(p);
            IntPtr fn = Marshal.ReadIntPtr(vt, slot * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer(fn, typeof(T)) as T;
        }

        private static void SafeRelease(ref IntPtr p)
        {
            if (p != IntPtr.Zero)
            {
                Marshal.Release(p);
                p = IntPtr.Zero;
            }
        }

        private static ulong Pack2UInt32(uint high, uint low)
        {
            return ((ulong)high << 32) | low;
        }

        private static bool _mfStarted;
        private static readonly object _mfLock = new object();

        private static void EnsureMfStarted()
        {
            lock (_mfLock)
            {
                if (!_mfStarted)
                {
                    MFStartup(0x00020070, 0);
                    _mfStarted = true;
                }
            }
        }

        public H264Encoder(int width, int height, int fps, int bitrateBps, bool preferHardware = true)
        {
            EnsureMfStarted();
            Width = width;
            Height = height;
            Fps = fps;
            BitrateBps = bitrateBps;

            Exception lastErr = null;
            // Try hardware MFTs first, then software fallback
            uint[] enumFlagsList = preferHardware
                ? new uint[] { 0x44 /* HARDWARE | SORTANDFILTER */, 0x51 /* SYNC | LOCALMFT | SORTANDFILTER */ }
                : new uint[] { 0x51 };

            foreach (uint enumFlags in enumFlagsList)
            {
                if (TryInitEncoder(enumFlags, out lastErr))
                {
                    return;
                }
            }
            throw new InvalidOperationException("Failed to initialize any Media Foundation H.264 encoder: " + (lastErr != null ? lastErr.Message : "none found"));
        }

        private bool TryInitEncoder(uint enumFlags, out Exception lastErr)
        {
            lastErr = null;
            var outType = new MFT_REGISTER_TYPE_INFO { guidMajorType = MFMediaType_Video, guidSubtype = MFVideoFormat_H264 };
            IntPtr ppActivates = IntPtr.Zero;
            uint count = 0;
            int hr = MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, enumFlags, IntPtr.Zero, ref outType, out ppActivates, out count);
            if (hr < 0 || count == 0) return false;

            try
            {
                for (int i = 0; i < count; i++)
                {
                    IntPtr act = Marshal.ReadIntPtr(ppActivates, i * IntPtr.Size);
                    try
                    {
                        string name = GetFriendlyName(act);
                        uint mftFlags = 0;
                        Guid fg = MF_TRANSFORM_FLAGS_Attribute;
                        VT<GetUINT32Del>(act, 7)(act, ref fg, out mftFlags);

                        if (InitSingleActivate(act, name, (mftFlags & 0x4) != 0))
                        {
                            // AddRef _activate so finally can release all enumerated pointers safely
                            Marshal.AddRef(act);
                            _activate = act;
                            return true;
                        }
                    }
                    catch (Exception ex)
                    {
                        lastErr = ex;
                        CleanupMft();
                    }
                }
            }
            finally
            {
                for (int i = 0; i < count; i++)
                {
                    IntPtr act = Marshal.ReadIntPtr(ppActivates, i * IntPtr.Size);
                    if (act != IntPtr.Zero) Marshal.Release(act);
                }
                if (ppActivates != IntPtr.Zero) Marshal.FreeCoTaskMem(ppActivates);
            }
            return false;
        }

        private static string GetFriendlyName(IntPtr attrs)
        {
            try
            {
                Guid g = MFT_FRIENDLY_NAME_Attribute;
                uint len = 0;
                if (VT<GetStringLenDel>(attrs, 11)(attrs, ref g, out len) == 0 && len > 0)
                {
                    var sb = new System.Text.StringBuilder((int)len + 2);
                    VT<GetStringDel>(attrs, 12)(attrs, ref g, sb, len + 2, out len);
                    return sb.ToString();
                }
            }
            catch { }
            return "H264 Encoder MFT";
        }

        private bool InitSingleActivate(IntPtr act, string name, bool isHw)
        {
            Guid iidMft = IID_IMFTransform;
            int hr = VT<ActivateObjectDel>(act, 33)(act, ref iidMft, out _mft);
            if (hr < 0 || _mft == IntPtr.Zero) return false;

            EncoderName = name;
            IsHardware = isHw;

            // Check if Async MFT and unlock
            _isAsync = false;
            IntPtr mftAttrs = IntPtr.Zero;
            if (VT<GetAttributesDel>(_mft, 8)(_mft, out mftAttrs) == 0 && mftAttrs != IntPtr.Zero)
            {
                try
                {
                    Guid gAsync = MF_TRANSFORM_ASYNC;
                    uint asyncVal = 0;
                    if (VT<GetUINT32Del>(mftAttrs, 7)(mftAttrs, ref gAsync, out asyncVal) == 0 && asyncVal != 0)
                    {
                        _isAsync = true;
                        Guid gUnlock = MF_TRANSFORM_ASYNC_UNLOCK;
                        VT<SetUINT32Del>(mftAttrs, 21)(mftAttrs, ref gUnlock, 1);
                    }
                }
                finally { SafeRelease(ref mftAttrs); }
            }

            if (_isAsync)
            {
                Guid iidEv = IID_IMFMediaEventGenerator;
                hr = VT<QueryInterfaceDel>(_mft, 0)(_mft, ref iidEv, out _eventGen);
                if (hr < 0 || _eventGen == IntPtr.Zero) return false;
            }

            // Stream IDs (E_NOTIMPL means 0 and 0)
            uint[] inIds = new uint[1];
            uint[] outIds = new uint[1];
            hr = VT<GetStreamIDsDel>(_mft, 5)(_mft, 1, inIds, 1, outIds);
            if (hr == 0) { _inputStreamId = inIds[0]; _outputStreamId = outIds[0]; }
            else { _inputStreamId = 0; _outputStreamId = 0; }

            // Query ICodecAPI for low-latency tuning
            Guid iidCodec = IID_ICodecAPI;
            if (VT<QueryInterfaceDel>(_mft, 0)(_mft, ref iidCodec, out _codecApi) == 0 && _codecApi != IntPtr.Zero)
            {
                _codecApiObj = (ICodecAPI)Marshal.GetObjectForIUnknown(_codecApi);
                ConfigureLowLatencyCodecApi();
            }

            // Configure Output Media Type (H.264)
            IntPtr outMediaType = IntPtr.Zero;
            IntPtr inMediaType = IntPtr.Zero;
            try
            {
                hr = MFCreateMediaType(out outMediaType);
                if (hr < 0) return false;

                SetGuidAttr(outMediaType, MF_MT_MAJOR_TYPE, MFMediaType_Video);
                SetGuidAttr(outMediaType, MF_MT_SUBTYPE, MFVideoFormat_H264);
                SetUInt32Attr(outMediaType, MF_MT_AVG_BITRATE, (uint)BitrateBps);
                SetUInt32Attr(outMediaType, MF_MT_INTERLACE_MODE, 2); // Progressive
                SetUInt64Attr(outMediaType, MF_MT_FRAME_SIZE, Pack2UInt32((uint)Width, (uint)Height));
                SetUInt64Attr(outMediaType, MF_MT_FRAME_RATE, Pack2UInt32((uint)Fps, 1));
                SetUInt64Attr(outMediaType, MF_MT_PIXEL_ASPECT_RATIO, Pack2UInt32(1, 1));
                SetUInt32Attr(outMediaType, MF_MT_MPEG2_PROFILE, 66); // Constrained Baseline (fastest decode, zero B-frames!)

                hr = VT<SetOutputTypeDel>(_mft, 16)(_mft, _outputStreamId, outMediaType, 0);
                if (hr < 0)
                {
                    // Retry with Main profile (77)
                    SetUInt32Attr(outMediaType, MF_MT_MPEG2_PROFILE, 77);
                    hr = VT<SetOutputTypeDel>(_mft, 16)(_mft, _outputStreamId, outMediaType, 0);
                    if (hr < 0) return false;
                }

                // Configure Input Media Type (NV12)
                hr = MFCreateMediaType(out inMediaType);
                if (hr < 0) return false;

                SetGuidAttr(inMediaType, MF_MT_MAJOR_TYPE, MFMediaType_Video);
                SetGuidAttr(inMediaType, MF_MT_SUBTYPE, MFVideoFormat_NV12);
                SetUInt32Attr(inMediaType, MF_MT_INTERLACE_MODE, 2);
                SetUInt64Attr(inMediaType, MF_MT_FRAME_SIZE, Pack2UInt32((uint)Width, (uint)Height));
                SetUInt64Attr(inMediaType, MF_MT_FRAME_RATE, Pack2UInt32((uint)Fps, 1));
                SetUInt64Attr(inMediaType, MF_MT_PIXEL_ASPECT_RATIO, Pack2UInt32(1, 1));

                hr = VT<SetInputTypeDel>(_mft, 15)(_mft, _inputStreamId, inMediaType, 0);
                if (hr < 0) return false;
            }
            finally
            {
                SafeRelease(ref outMediaType);
                SafeRelease(ref inMediaType);
            }

            // Re-apply ICodecAPI settings after types are set (some MFTs require it post-SetInputType)
            ConfigureLowLatencyCodecApi();

            MFT_OUTPUT_STREAM_INFO outInfo;
            hr = VT<GetOutputStreamInfoDel>(_mft, 7)(_mft, _outputStreamId, out outInfo);
            if (hr < 0) return false;
            _mftProvidesSamples = (outInfo.dwFlags & 0x300) != 0; // PROVIDES_SAMPLES | CAN_PROVIDE_SAMPLES
            _outputBufferSize = outInfo.cbSize > 0 ? outInfo.cbSize : (uint)(Width * Height);

            // Start streaming
            VT<ProcessMessageDel>(_mft, 23)(_mft, 0x10000000, IntPtr.Zero); // MFT_MESSAGE_NOTIFY_BEGIN_STREAMING
            VT<ProcessMessageDel>(_mft, 23)(_mft, 0x10000003, IntPtr.Zero); // MFT_MESSAGE_NOTIFY_START_OF_STREAM

            return true;
        }

        private void ConfigureLowLatencyCodecApi()
        {
            if (_codecApiObj == null) return;
            SetCodecProp(CODECAPI_AVLowLatencyMode, true);
            SetCodecProp(CODECAPI_AVEncMPVDefaultBPictureCount, (uint)0);
            SetCodecProp(CODECAPI_AVEncCommonRateControlMode, (uint)3); // LowDelayVBR (3)
            SetCodecProp(CODECAPI_AVEncCommonMeanBitRate, (uint)BitrateBps);
            SetCodecProp(CODECAPI_AVEncCommonQualityVsSpeed, (uint)0); // Max speed
            SetCodecProp(CODECAPI_AVEncMPVGOPSize, (uint)(Fps * 2));
        }

        private void SetCodecProp(Guid prop, object val)
        {
            if (_codecApiObj == null) return;
            try
            {
                Guid g = prop;
                object v = val;
                _codecApiObj.SetValue(ref g, ref v);
            }
            catch { }
        }

        public void SetBitrate(int newBitrateBps)
        {
            BitrateBps = newBitrateBps;
            SetCodecProp(CODECAPI_AVEncCommonMeanBitRate, (uint)newBitrateBps);
        }

        public void RequestKeyframe()
        {
            SetCodecProp(CODECAPI_AVEncVideoForceKeyFrame, (uint)1);
        }

        private static void SetGuidAttr(IntPtr attrs, Guid key, Guid val)
        {
            Guid k = key, v = val;
            VT<SetGUIDDel>(attrs, 24)(attrs, ref k, ref v);
        }

        private static void SetUInt32Attr(IntPtr attrs, Guid key, uint val)
        {
            Guid k = key;
            VT<SetUINT32Del>(attrs, 21)(attrs, ref k, val);
        }

        private static void SetUInt64Attr(IntPtr attrs, Guid key, ulong val)
        {
            Guid k = key;
            VT<SetUINT64Del>(attrs, 22)(attrs, ref k, val);
        }

        public List<EncodedFrame> EncodeFrame(byte[] nv12Data, bool forceKeyframe)
        {
            var results = new List<EncodedFrame>(1);
            if (_mft == IntPtr.Zero) return results;

            if (forceKeyframe) RequestKeyframe();

            long duration = 10000000L / Math.Max(1, Fps);
            long timestamp = _frameIndex * duration;
            _frameIndex++;

            IntPtr sample = IntPtr.Zero;
            IntPtr buffer = IntPtr.Zero;
            try
            {
                int hr = MFCreateSample(out sample);
                if (hr < 0) return results;
                hr = MFCreateMemoryBuffer((uint)nv12Data.Length, out buffer);
                if (hr < 0) return results;

                IntPtr pData;
                uint maxLen, curLen;
                hr = VT<LockBufDel>(buffer, 3)(buffer, out pData, out maxLen, out curLen);
                if (hr < 0) return results;
                Marshal.Copy(nv12Data, 0, pData, nv12Data.Length);
                VT<UnlockBufDel>(buffer, 4)(buffer);
                VT<SetCurrentLenDel>(buffer, 6)(buffer, (uint)nv12Data.Length);

                VT<AddBufferDel>(sample, 42)(sample, buffer);
                VT<SetSampleTimeDel>(sample, 36)(sample, timestamp);
                VT<SetSampleDurationDel>(sample, 38)(sample, duration);

                if (_isAsync)
                {
                    EncodeAsync(sample, timestamp, results);
                }
                else
                {
                    EncodeSync(sample, timestamp, results);
                }
            }
            finally
            {
                SafeRelease(ref buffer);
                SafeRelease(ref sample);
            }
            return results;
        }

        private void EncodeAsync(IntPtr inputSample, long timestamp, List<EncodedFrame> results)
        {
            // Media Foundation Async MFT Event Types (mfobjects.h):
            // METransformNeedInput = 601, METransformHaveOutput = 602
            const uint METransformNeedInput = 601;
            const uint METransformHaveOutput = 602;
            const uint MF_EVENT_FLAG_NO_WAIT = 1;

            // 1. Wait for METransformNeedInput (601), draining any output events first
            if (!_needInputPending)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 150)
                {
                    IntPtr ev = IntPtr.Zero;
                    int hr = VT<GetEventDel>(_eventGen, 3)(_eventGen, MF_EVENT_FLAG_NO_WAIT, out ev);
                    if (hr != 0 || ev == IntPtr.Zero)
                    {
                        System.Threading.Thread.Sleep(1);
                        continue;
                    }
                    try
                    {
                        uint met;
                        VT<EventGetTypeDel>(ev, 33)(ev, out met);
                        if (met == METransformNeedInput)
                        {
                            _needInputPending = true;
                            break;
                        }
                        else if (met == METransformHaveOutput)
                        {
                            PullOneOutput(timestamp, results);
                        }
                    }
                    finally { SafeRelease(ref ev); }
                }
            }

            if (!_needInputPending) return;

            // 2. Feed input sample
            int hrIn = VT<ProcessInputDel>(_mft, 24)(_mft, _inputStreamId, inputSample, 0);
            _needInputPending = false;
            if (hrIn < 0) return;

            // 3. Wait briefly for METransformHaveOutput (602) for immediate zero-latency delivery
            var swOut = System.Diagnostics.Stopwatch.StartNew();
            while (swOut.ElapsedMilliseconds < 40)
            {
                IntPtr ev = IntPtr.Zero;
                int hr = VT<GetEventDel>(_eventGen, 3)(_eventGen, MF_EVENT_FLAG_NO_WAIT, out ev);
                if (hr != 0 || ev == IntPtr.Zero)
                {
                    System.Threading.Thread.Sleep(0);
                    if (swOut.ElapsedMilliseconds > 2) System.Threading.Thread.Sleep(1);
                    continue;
                }
                try
                {
                    uint met;
                    VT<EventGetTypeDel>(ev, 33)(ev, out met);
                    if (met == METransformHaveOutput)
                    {
                        PullOneOutput(timestamp, results);
                        break;
                    }
                    else if (met == METransformNeedInput)
                    {
                        // Hardware pipeline wants 1 more frame before emitting output
                        _needInputPending = true;
                        break;
                    }
                }
                finally { SafeRelease(ref ev); }
            }
        }

        private void EncodeSync(IntPtr inputSample, long timestamp, List<EncodedFrame> results)
        {
            int hr = VT<ProcessInputDel>(_mft, 24)(_mft, _inputStreamId, inputSample, 0);
            if (hr < 0) return;

            for (int i = 0; i < 4; i++)
            {
                if (!PullOneOutput(timestamp, results)) break;
            }
        }

        private bool PullOneOutput(long fallbackTs, List<EncodedFrame> results)
        {
            const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
            const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);

            for (int attempt = 0; attempt < 2; attempt++)
            {
                IntPtr allocSample = IntPtr.Zero;
                IntPtr allocBuf = IntPtr.Zero;
                var outBuf = new MFT_OUTPUT_DATA_BUFFER { dwStreamID = _outputStreamId };

                try
                {
                    if (!_mftProvidesSamples)
                    {
                        MFCreateSample(out allocSample);
                        MFCreateMemoryBuffer(_outputBufferSize, out allocBuf);
                        VT<AddBufferDel>(allocSample, 42)(allocSample, allocBuf);
                        outBuf.pSample = allocSample;
                    }

                    uint status;
                    int hr = VT<ProcessOutputDel>(_mft, 25)(_mft, 0, 1, ref outBuf, out status);

                    if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
                    {
                        // Hardware MFT (e.g. Intel QSV) signals finalized H.264 output type; acknowledge and retry!
                        IntPtr newOutType = IntPtr.Zero;
                        if (VT<GetOutputAvailableTypeDel>(_mft, 14)(_mft, _outputStreamId, 0, out newOutType) == 0 && newOutType != IntPtr.Zero)
                        {
                            try
                            {
                                VT<SetOutputTypeDel>(_mft, 16)(_mft, _outputStreamId, newOutType, 0);
                                MFT_OUTPUT_STREAM_INFO osi;
                                if (VT<GetOutputStreamInfoDel>(_mft, 7)(_mft, _outputStreamId, out osi) == 0)
                                {
                                    _mftProvidesSamples = (osi.dwFlags & 0x300) != 0;
                                    if (osi.cbSize > 0) _outputBufferSize = osi.cbSize;
                                }
                            }
                            finally { SafeRelease(ref newOutType); }
                        }
                        if (outBuf.pEvents != IntPtr.Zero) Marshal.Release(outBuf.pEvents);
                        continue; // retry ProcessOutput immediately!
                    }

                    if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) return false;
                    if (hr < 0 || outBuf.pSample == IntPtr.Zero) return false;

                    IntPtr contigBuf = IntPtr.Zero;
                    try
                    {
                        if (VT<ConvertToContiguousBufferDel>(outBuf.pSample, 41)(outBuf.pSample, out contigBuf) == 0 && contigBuf != IntPtr.Zero)
                        {
                            IntPtr pData;
                            uint maxLen, curLen;
                            if (VT<LockBufDel>(contigBuf, 3)(contigBuf, out pData, out maxLen, out curLen) == 0 && curLen > 0)
                            {
                                byte[] raw = new byte[curLen];
                                Marshal.Copy(pData, raw, 0, (int)curLen);
                                VT<UnlockBufDel>(contigBuf, 4)(contigBuf);

                                uint cleanPoint = 0;
                                Guid gClean = MFSampleExtension_CleanPoint;
                                VT<GetUINT32Del>(outBuf.pSample, 7)(outBuf.pSample, ref gClean, out cleanPoint);

                                bool isIdr = (cleanPoint != 0) || ContainsNalType(raw, 5);
                                UpdateCachedSpsPps(raw);

                                // Guarantee every IDR frame begins with SPS+PPS so Android MediaCodec can always recover instantaneously
                                if (isIdr && CachedSpsPps != null && !ContainsNalType(raw, 7))
                                {
                                    byte[] combined = new byte[CachedSpsPps.Length + raw.Length];
                                    Buffer.BlockCopy(CachedSpsPps, 0, combined, 0, CachedSpsPps.Length);
                                    Buffer.BlockCopy(raw, 0, combined, CachedSpsPps.Length, raw.Length);
                                    raw = combined;
                                }

                                results.Add(new EncodedFrame
                                {
                                    Data = raw,
                                    IsKeyframe = isIdr,
                                    TimestampHns = fallbackTs
                                });
                            }
                        }
                    }
                    finally
                    {
                        SafeRelease(ref contigBuf);
                        if (_mftProvidesSamples && outBuf.pSample != IntPtr.Zero)
                        {
                            Marshal.Release(outBuf.pSample);
                        }
                        if (outBuf.pEvents != IntPtr.Zero)
                        {
                            Marshal.Release(outBuf.pEvents);
                        }
                    }
                    return true;
                }
                finally
                {
                    SafeRelease(ref allocBuf);
                    SafeRelease(ref allocSample);
                }
            }
            return false;
        }

        private static bool ContainsNalType(byte[] data, int targetType)
        {
            int len = data.Length;
            for (int i = 0; i < len - 4; i++)
            {
                if (data[i] == 0 && data[i + 1] == 0)
                {
                    if (data[i + 2] == 1)
                    {
                        if ((data[i + 3] & 0x1F) == targetType) return true;
                    }
                    else if (data[i + 2] == 0 && data[i + 3] == 1 && i + 4 < len)
                    {
                        if ((data[i + 4] & 0x1F) == targetType) return true;
                    }
                }
            }
            return false;
        }

        private void UpdateCachedSpsPps(byte[] data)
        {
            // Extract SPS (7) and PPS (8) NAL units if present
            var nalStarts = new List<int>();
            int len = data.Length;
            for (int i = 0; i < len - 3; i++)
            {
                if (data[i] == 0 && data[i + 1] == 0)
                {
                    if (data[i + 2] == 1)
                    {
                        nalStarts.Add(i);
                        i += 2;
                    }
                    else if (data[i + 2] == 0 && i + 3 < len && data[i + 3] == 1)
                    {
                        nalStarts.Add(i);
                        i += 3;
                    }
                }
            }
            if (nalStarts.Count == 0) return;

            byte[] sps = null, pps = null;
            for (int idx = 0; idx < nalStarts.Count; idx++)
            {
                int start = nalStarts[idx];
                int end = (idx + 1 < nalStarts.Count) ? nalStarts[idx + 1] : len;
                int scLen = (data[start + 2] == 1) ? 3 : 4;
                if (start + scLen >= end) continue;
                int nalType = data[start + scLen] & 0x1F;
                if (nalType == 7)
                {
                    sps = new byte[end - start];
                    Buffer.BlockCopy(data, start, sps, 0, sps.Length);
                }
                else if (nalType == 8)
                {
                    pps = new byte[end - start];
                    Buffer.BlockCopy(data, start, pps, 0, pps.Length);
                }
            }
            if (sps != null && pps != null)
            {
                byte[] combined = new byte[sps.Length + pps.Length];
                Buffer.BlockCopy(sps, 0, combined, 0, sps.Length);
                Buffer.BlockCopy(pps, 0, combined, sps.Length, pps.Length);
                CachedSpsPps = combined;
            }
        }

        private void CleanupMft()
        {
            if (_codecApiObj != null)
            {
                try { Marshal.ReleaseComObject(_codecApiObj); } catch { }
                _codecApiObj = null;
            }
            SafeRelease(ref _codecApi);
            SafeRelease(ref _eventGen);
            SafeRelease(ref _mft);
            if (_activate != IntPtr.Zero)
            {
                try { VT<ShutdownObjectDel>(_activate, 34)(_activate); } catch { }
                SafeRelease(ref _activate);
            }
            _needInputPending = false;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CleanupMft();
        }
    }
}
