using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace ZeroDeskHost
{
    /// <summary>
    /// Low-latency Windows WASAPI Loopback audio capture with zero-delay Stereo IMA-ADPCM encoding.
    /// Packet format:
    /// [0..1] uint16 sampleRate (e.g. 48000 or 44100)
    /// [2..3] uint16 pairCount (e.g. 480 = 10ms)
    /// [4..5] int16  leftPred
    /// [6]    byte   leftIndex
    /// [7..8] int16  rightPred
    /// [9]    byte   rightIndex
    /// [10..] pairCount bytes: each byte = (rightNibble << 4) | (leftNibble & 0x0F)
    /// </summary>
    public unsafe class AudioCapture : IDisposable
    {
        public event Action<byte[]> OnAudioPacket;
        public bool IsRunning { get; private set; }
        public int SampleRate { get; private set; }

        private volatile bool _stop;
        private Thread _thread;

        private static readonly Guid CLSID_MMDeviceEnumerator = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        private static readonly Guid IID_IMMDeviceEnumerator = new Guid("A95664D2-9614-4F35-A746-DE8DB63617E6");
        private static readonly Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        private static readonly Guid IID_IAudioCaptureClient = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");

        private static readonly int[] StepTable = {
            7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
            50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143, 157, 173, 190, 209, 230,
            253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658, 724, 796, 876, 963,
            1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499, 2749, 3024, 3327,
            3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487,
            12635, 13899, 15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
        };

        private static readonly int[] IndexTable = {
            -1, -1, -1, -1, 2, 4, 6, 8,
            -1, -1, -1, -1, 2, 4, 6, 8
        };

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [DllImport("ole32.dll")]
        private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

        [DllImport("ole32.dll")]
        private static extern void CoUninitialize();

        [DllImport("ole32.dll")]
        private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint clsCtx, ref Guid iid, out IntPtr ppv);

        [DllImport("ole32.dll")]
        private static extern void CoTaskMemFree(IntPtr pv);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetDefaultEndpointDel(IntPtr p, int dataFlow, int role, out IntPtr ppDevice);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ActivateDel(IntPtr p, ref Guid iid, uint clsCtx, IntPtr actParams, out IntPtr ppv);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetMixFormatDel(IntPtr p, out IntPtr ppFmt);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int InitClientDel(IntPtr p, int shareMode, uint streamFlags, long hnsBufDur, long hnsPer, IntPtr pFmt, IntPtr sessionGuid);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int StartStopDel(IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetServiceDel(IntPtr p, ref Guid riid, out IntPtr ppv);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetNextPacketSizeDel(IntPtr p, out uint frames);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetBufferDel(IntPtr p, out IntPtr ppData, out uint numFrames, out uint flags, out ulong devPos, out ulong qpcPos);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ReleaseBufferDel(IntPtr p, uint numFrames);

        private static T VT<T>(IntPtr p, int slot) where T : class
        {
            return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(p), slot * IntPtr.Size), typeof(T)) as T;
        }

        private static void SafeRelease(ref IntPtr p)
        {
            if (p != IntPtr.Zero) { Marshal.Release(p); p = IntPtr.Zero; }
        }

        public void Start()
        {
            if (IsRunning) return;
            _stop = false;
            _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "ZeroDesk-WASAPI", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        public void Stop()
        {
            _stop = true;
            if (_thread != null && _thread.IsAlive)
            {
                _thread.Join(500);
            }
            IsRunning = false;
        }

        private void CaptureLoop()
        {
            CoInitializeEx(IntPtr.Zero, 0); // COINIT_MULTITHREADED
            try
            {
                while (!_stop)
                {
                    RunSession();
                    if (!_stop) Thread.Sleep(1000);
                }
            }
            finally
            {
                CoUninitialize();
                IsRunning = false;
            }
        }

        private void RunSession()
        {
            IntPtr enumerator = IntPtr.Zero;
            IntPtr device = IntPtr.Zero;
            IntPtr audioClient = IntPtr.Zero;
            IntPtr captureClient = IntPtr.Zero;
            IntPtr pMixFmt = IntPtr.Zero;

            try
            {
                Guid clsid = CLSID_MMDeviceEnumerator;
                Guid iidEnum = IID_IMMDeviceEnumerator;
                if (CoCreateInstance(ref clsid, IntPtr.Zero, 23, ref iidEnum, out enumerator) < 0) return;

                // eRender = 0, eConsole = 0
                if (VT<GetDefaultEndpointDel>(enumerator, 4)(enumerator, 0, 0, out device) < 0) return;

                Guid iidClient = IID_IAudioClient;
                if (VT<ActivateDel>(device, 3)(device, ref iidClient, 23, IntPtr.Zero, out audioClient) < 0) return;

                if (VT<GetMixFormatDel>(audioClient, 8)(audioClient, out pMixFmt) < 0 || pMixFmt == IntPtr.Zero) return;

                var wfx = (WAVEFORMATEX)Marshal.PtrToStructure(pMixFmt, typeof(WAVEFORMATEX));
                SampleRate = (int)wfx.nSamplesPerSec;
                int channels = wfx.nChannels;
                int bitsPerSample = wfx.wBitsPerSample;
                bool isFloat = (wfx.wFormatTag == 3) || (wfx.wFormatTag == 0xFFFE && bitsPerSample == 32);

                // AUDCLNT_SHAREMODE_SHARED = 0, AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000
                // Buffer duration = 20ms (200,000 * 100ns)
                int hr = VT<InitClientDel>(audioClient, 3)(audioClient, 0, 0x00020000, 200000, 0, pMixFmt, IntPtr.Zero);
                if (hr < 0) return;

                Guid iidCap = IID_IAudioCaptureClient;
                if (VT<GetServiceDel>(audioClient, 14)(audioClient, ref iidCap, out captureClient) < 0) return;

                if (VT<StartStopDel>(audioClient, 10)(audioClient) < 0) return;
                IsRunning = true;

                // Accumulate 10ms chunks (e.g. 480 stereo pairs @ 48kHz)
                int chunkPairs = Math.Max(240, SampleRate / 100);
                short[] pcmL = new short[chunkPairs];
                short[] pcmR = new short[chunkPairs];
                int accum = 0;

                int predL = 0, idxL = 0;
                int predR = 0, idxR = 0;

                while (!_stop)
                {
                    uint nextFrames = 0;
                    hr = VT<GetNextPacketSizeDel>(captureClient, 5)(captureClient, out nextFrames);
                    if (hr < 0) break; // audio device changed / disconnected -> re-init

                    if (nextFrames == 0)
                    {
                        Thread.Sleep(4);
                        continue;
                    }

                    while (nextFrames > 0 && !_stop)
                    {
                        IntPtr pData;
                        uint numFrames, flags;
                        ulong devPos, qpcPos;
                        hr = VT<GetBufferDel>(captureClient, 3)(captureClient, out pData, out numFrames, out flags, out devPos, out qpcPos);
                        if (hr < 0) break;

                        bool isSilent = (flags & 0x2) != 0 || pData == IntPtr.Zero;
                        try
                        {
                            for (uint i = 0; i < numFrames; i++)
                            {
                                short l = 0, r = 0;
                                if (!isSilent)
                                {
                                    if (isFloat)
                                    {
                                        float* fp = (float*)pData + i * channels;
                                        float fl = fp[0];
                                        float fr = channels >= 2 ? fp[1] : fl;
                                        if (fl > 1f) fl = 1f; else if (fl < -1f) fl = -1f;
                                        if (fr > 1f) fr = 1f; else if (fr < -1f) fr = -1f;
                                        l = (short)(fl * 32767f);
                                        r = (short)(fr * 32767f);
                                    }
                                    else if (bitsPerSample == 16)
                                    {
                                        short* sp = (short*)pData + i * channels;
                                        l = sp[0];
                                        r = channels >= 2 ? sp[1] : l;
                                    }
                                }

                                pcmL[accum] = l;
                                pcmR[accum] = r;
                                accum++;

                                if (accum >= chunkPairs)
                                {
                                    // Silence suppression: skip if peak amplitude < 12
                                    int peak = 0;
                                    for (int k = 0; k < chunkPairs; k++)
                                    {
                                        int al = pcmL[k] < 0 ? -pcmL[k] : pcmL[k];
                                        int ar = pcmR[k] < 0 ? -pcmR[k] : pcmR[k];
                                        if (al > peak) peak = al;
                                        if (ar > peak) peak = ar;
                                    }

                                    if (peak >= 12)
                                    {
                                        byte[] pkt = EncodeImaAdpcmStereo(SampleRate, pcmL, pcmR, chunkPairs, ref predL, ref idxL, ref predR, ref idxR);
                                        var cb = OnAudioPacket;
                                        if (cb != null) cb(pkt);
                                    }
                                    accum = 0;
                                }
                            }
                        }
                        finally
                        {
                            VT<ReleaseBufferDel>(captureClient, 4)(captureClient, numFrames);
                        }

                        if (VT<GetNextPacketSizeDel>(captureClient, 5)(captureClient, out nextFrames) < 0) break;
                    }
                }

                try { VT<StartStopDel>(audioClient, 11)(audioClient); } catch { }
            }
            catch { }
            finally
            {
                IsRunning = false;
                if (pMixFmt != IntPtr.Zero) CoTaskMemFree(pMixFmt);
                SafeRelease(ref captureClient);
                SafeRelease(ref audioClient);
                SafeRelease(ref device);
                SafeRelease(ref enumerator);
            }
        }

        public static byte[] EncodeImaAdpcmStereo(int sampleRate, short[] left, short[] right, int count,
            ref int predL, ref int idxL, ref int predR, ref int idxR)
        {
            byte[] pkt = new byte[10 + count];
            Protocol.WriteU16(pkt, 0, (ushort)sampleRate);
            Protocol.WriteU16(pkt, 2, (ushort)count);
            Protocol.WriteI16(pkt, 4, (short)predL);
            pkt[6] = (byte)idxL;
            Protocol.WriteI16(pkt, 7, (short)predR);
            pkt[9] = (byte)idxR;

            for (int i = 0; i < count; i++)
            {
                int nl = EncodeNibble(left[i], ref predL, ref idxL);
                int nr = EncodeNibble(right[i], ref predR, ref idxR);
                pkt[10 + i] = (byte)((nr << 4) | (nl & 0x0F));
            }
            return pkt;
        }

        private static int EncodeNibble(short sample, ref int predictor, ref int index)
        {
            int step = StepTable[index];
            int diff = sample - predictor;
            int nibble = 0;
            if (diff < 0)
            {
                nibble = 8;
                diff = -diff;
            }
            int vpdiff = step >> 3;
            if (diff >= step) { nibble |= 4; diff -= step; vpdiff += step; }
            step >>= 1;
            if (diff >= step) { nibble |= 2; diff -= step; vpdiff += step; }
            step >>= 1;
            if (diff >= step) { nibble |= 1; vpdiff += step; }

            if ((nibble & 8) != 0) predictor -= vpdiff;
            else predictor += vpdiff;

            if (predictor > 32767) predictor = 32767;
            else if (predictor < -32768) predictor = -32768;

            index += IndexTable[nibble];
            if (index < 0) index = 0;
            else if (index > 88) index = 88;

            return nibble;
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
