using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace ZeroDeskHost
{
    /// <summary>
    /// Thread-safe Win32 Unicode clipboard reader/writer + zero-overhead change sequence counter.
    /// Works cleanly from background threads without requiring STA WinForms marshaling.
    /// </summary>
    public static class ClipboardHelper
    {
        private const uint CF_UNICODETEXT = 13;
        private const uint GMEM_MOVEABLE = 0x0002;
        public const int MaxTcpClipboardBytes = 65536;
        public const int MaxUdpClipboardBytes = 1080;

        [DllImport("user32.dll")]
        private static extern uint GetClipboardSequenceNumber();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll")]
        private static extern bool IsClipboardFormatAvailable(uint format);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetClipboardData(uint uFormat);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalUnlock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalFree(IntPtr hMem);

        public static uint GetSequenceNumber()
        {
            try { return GetClipboardSequenceNumber(); }
            catch { return 0; }
        }

        public static bool TryGetUnicodeText(out string text)
        {
            text = null;
            try
            {
                // Never touch clipboard if it holds a screenshot image (CF_BITMAP=2 / CF_DIB=8) or no text
                if (!IsClipboardFormatAvailable(CF_UNICODETEXT)) return false;
                if (IsClipboardFormatAvailable(2) || IsClipboardFormatAvailable(8)) return false;
                bool opened = false;
                for (int i = 0; i < 4; i++)
                {
                    if (OpenClipboard(IntPtr.Zero)) { opened = true; break; }
                    Thread.Sleep(15);
                }
                if (!opened) return false;
                try
                {
                    IntPtr hData = GetClipboardData(CF_UNICODETEXT);
                    if (hData == IntPtr.Zero) return false;
                    IntPtr ptr = GlobalLock(hData);
                    if (ptr == IntPtr.Zero) return false;
                    try
                    {
                        text = Marshal.PtrToStringUni(ptr);
                        return !string.IsNullOrEmpty(text);
                    }
                    finally
                    {
                        GlobalUnlock(hData);
                    }
                }
                finally
                {
                    CloseClipboard();
                }
            }
            catch { return false; }
        }

        public static bool TrySetUnicodeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            try
            {
                bool opened = false;
                for (int i = 0; i < 4; i++)
                {
                    if (OpenClipboard(IntPtr.Zero)) { opened = true; break; }
                    Thread.Sleep(15);
                }
                if (!opened) return false;
                try
                {
                    if (!EmptyClipboard()) return false;
                    byte[] raw = Encoding.Unicode.GetBytes(text + "\0");
                    IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)raw.Length);
                    if (hGlobal == IntPtr.Zero) return false;
                    IntPtr ptr = GlobalLock(hGlobal);
                    if (ptr == IntPtr.Zero)
                    {
                        GlobalFree(hGlobal);
                        return false;
                    }
                    try
                    {
                        Marshal.Copy(raw, 0, ptr, raw.Length);
                    }
                    finally
                    {
                        GlobalUnlock(hGlobal);
                    }
                    if (SetClipboardData(CF_UNICODETEXT, hGlobal) == IntPtr.Zero)
                    {
                        GlobalFree(hGlobal);
                        return false;
                    }
                    return true;
                }
                finally
                {
                    CloseClipboard();
                }
            }
            catch { return false; }
        }

        public static byte[] BuildClipboardPayload(string text, bool isUdp)
        {
            if (string.IsNullOrEmpty(text)) return null;
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            int maxBytes = isUdp ? MaxUdpClipboardBytes : MaxTcpClipboardBytes;
            int len = utf8.Length;
            if (len > maxBytes)
            {
                // Trim cleanly on UTF-8 character boundary
                len = maxBytes;
                while (len > 0 && (utf8[len - 1] & 0xC0) == 0x80) len--;
                if (len > 0 && (utf8[len - 1] & 0x80) != 0) len--;
                if (len <= 0) return null;
            }
            byte[] pay = new byte[1 + len];
            pay[0] = Protocol.CTRL_CLIPBOARD;
            Buffer.BlockCopy(utf8, 0, pay, 1, len);
            return pay;
        }

        public static string ParseClipboardPayload(byte[] payload)
        {
            if (payload == null || payload.Length < 2 || payload[0] != Protocol.CTRL_CLIPBOARD) return null;
            try
            {
                return Encoding.UTF8.GetString(payload, 1, payload.Length - 1);
            }
            catch { return null; }
        }
    }
}
