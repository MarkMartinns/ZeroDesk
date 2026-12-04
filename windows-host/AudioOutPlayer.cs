using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace ZeroDeskHost
{
    /// <summary>
    /// Zero-dependency low-latency Windows waveOut player for ZeroDesk Stereo IMA-ADPCM packets.
    /// </summary>
    public class AudioOutPlayer : IDisposable
    {
        public volatile bool Muted;
        private IntPtr _hWaveOut = IntPtr.Zero;
        private int _sampleRate;
        private readonly object _lock = new object();
        private readonly Queue<PinnedWaveBuf> _inflight = new Queue<PinnedWaveBuf>();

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

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEHDR
        {
            public IntPtr lpData;
            public uint dwBufferLength;
            public uint dwBytesRecorded;
            public IntPtr dwUser;
            public uint dwFlags;
            public uint dwLoops;
            public IntPtr lpNext;
            public IntPtr reserved;
        }

        [DllImport("winmm.dll")]
        private static extern int waveOutOpen(out IntPtr hWaveOut, int uDeviceID, ref WAVEFORMATEX lpFormat, IntPtr dwCallback, IntPtr dwInstance, int fdwOpen);
        [DllImport("winmm.dll")]
        private static extern int waveOutPrepareHeader(IntPtr hWaveOut, IntPtr lpWaveOutHdr, int uSize);
        [DllImport("winmm.dll")]
        private static extern int waveOutUnprepareHeader(IntPtr hWaveOut, IntPtr lpWaveOutHdr, int uSize);
        [DllImport("winmm.dll")]
        private static extern int waveOutWrite(IntPtr hWaveOut, IntPtr lpWaveOutHdr, int uSize);
        [DllImport("winmm.dll")]
        private static extern int waveOutReset(IntPtr hWaveOut);
        [DllImport("winmm.dll")]
        private static extern int waveOutClose(IntPtr hWaveOut);

        private class PinnedWaveBuf
        {
            public GCHandle DataHandle;
            public IntPtr HdrPtr;
        }

        private void EnsureOpened(int sampleRate)
        {
            if (_hWaveOut != IntPtr.Zero && _sampleRate == sampleRate) return;
            CloseDevice();
            int rate = (sampleRate >= 8000 && sampleRate <= 96000) ? sampleRate : 48000;
            var wfx = new WAVEFORMATEX
            {
                wFormatTag = 1, // PCM
                nChannels = 2,
                nSamplesPerSec = (uint)rate,
                wBitsPerSample = 16,
                nBlockAlign = 4,
                nAvgBytesPerSec = (uint)(rate * 4),
                cbSize = 0
            };
            if (waveOutOpen(out _hWaveOut, -1, ref wfx, IntPtr.Zero, IntPtr.Zero, 0) == 0)
            {
                _sampleRate = rate;
            }
        }

        public void PlayAdpcmPacket(byte[] pkt)
        {
            if (Muted || pkt == null || pkt.Length < 11) return;
            int sr = Protocol.ReadU16(pkt, 0);
            int pairCount = Protocol.ReadU16(pkt, 2);
            if (pairCount <= 0 || 10 + pairCount > pkt.Length) return;

            int predL = Protocol.ReadI16(pkt, 4);
            int idxL = Math.Max(0, Math.Min(88, (int)pkt[6]));
            int predR = Protocol.ReadI16(pkt, 7);
            int idxR = Math.Max(0, Math.Min(88, (int)pkt[9]));

            byte[] pcm = new byte[pairCount * 4];
            for (int i = 0; i < pairCount; i++)
            {
                int packed = pkt[10 + i];
                int nl = packed & 0x0F;
                int nr = (packed >> 4) & 0x0F;

                int step = StepTable[idxL];
                int diff = step >> 3;
                if ((nl & 4) != 0) diff += step;
                if ((nl & 2) != 0) diff += step >> 1;
                if ((nl & 1) != 0) diff += step >> 2;
                predL = ((nl & 8) != 0) ? (predL - diff) : (predL + diff);
                if (predL > 32767) predL = 32767; else if (predL < -32768) predL = -32768;
                idxL = Math.Max(0, Math.Min(88, idxL + IndexTable[nl]));

                step = StepTable[idxR];
                diff = step >> 3;
                if ((nr & 4) != 0) diff += step;
                if ((nr & 2) != 0) diff += step >> 1;
                if ((nr & 1) != 0) diff += step >> 2;
                predR = ((nr & 8) != 0) ? (predR - diff) : (predR + diff);
                if (predR > 32767) predR = 32767; else if (predR < -32768) predR = -32768;
                idxR = Math.Max(0, Math.Min(88, idxR + IndexTable[nr]));

                int off = i * 4;
                pcm[off] = (byte)(predL & 0xFF);
                pcm[off + 1] = (byte)((predL >> 8) & 0xFF);
                pcm[off + 2] = (byte)(predR & 0xFF);
                pcm[off + 3] = (byte)((predR >> 8) & 0xFF);
            }

            lock (_lock)
            {
                EnsureOpened(sr);
                if (_hWaveOut == IntPtr.Zero) return;

                ReclaimCompletedLocked();
                if (_inflight.Count > 12) return; // keep latency low by dropping backlog

                int hdrSize = Marshal.SizeOf(typeof(WAVEHDR));
                var handle = GCHandle.Alloc(pcm, GCHandleType.Pinned);
                IntPtr hdrPtr = Marshal.AllocHGlobal(hdrSize);
                var hdr = new WAVEHDR
                {
                    lpData = handle.AddrOfPinnedObject(),
                    dwBufferLength = (uint)pcm.Length
                };
                Marshal.StructureToPtr(hdr, hdrPtr, false);
                if (waveOutPrepareHeader(_hWaveOut, hdrPtr, hdrSize) == 0 && waveOutWrite(_hWaveOut, hdrPtr, hdrSize) == 0)
                {
                    _inflight.Enqueue(new PinnedWaveBuf { DataHandle = handle, HdrPtr = hdrPtr });
                }
                else
                {
                    Marshal.FreeHGlobal(hdrPtr);
                    handle.Free();
                }
            }
        }

        private void ReclaimCompletedLocked()
        {
            int hdrSize = Marshal.SizeOf(typeof(WAVEHDR));
            while (_inflight.Count > 0)
            {
                var b = _inflight.Peek();
                var hdr = (WAVEHDR)Marshal.PtrToStructure(b.HdrPtr, typeof(WAVEHDR));
                if ((hdr.dwFlags & 1) == 0) break; // WHDR_DONE = 1
                _inflight.Dequeue();
                waveOutUnprepareHeader(_hWaveOut, b.HdrPtr, hdrSize);
                Marshal.FreeHGlobal(b.HdrPtr);
                if (b.DataHandle.IsAllocated) b.DataHandle.Free();
            }
        }

        private void CloseDevice()
        {
            if (_hWaveOut != IntPtr.Zero)
            {
                try { waveOutReset(_hWaveOut); } catch { }
                int hdrSize = Marshal.SizeOf(typeof(WAVEHDR));
                while (_inflight.Count > 0)
                {
                    var b = _inflight.Dequeue();
                    try { waveOutUnprepareHeader(_hWaveOut, b.HdrPtr, hdrSize); } catch { }
                    Marshal.FreeHGlobal(b.HdrPtr);
                    if (b.DataHandle.IsAllocated) b.DataHandle.Free();
                }
                try { waveOutClose(_hWaveOut); } catch { }
                _hWaveOut = IntPtr.Zero;
            }
        }

        public void Dispose()
        {
            lock (_lock) CloseDevice();
        }
    }
}
