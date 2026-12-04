using System;
using System.Runtime.InteropServices;
using System.Text;

namespace ZeroDeskHost
{
    public static class InputInjector
    {
        private const uint INPUT_MOUSE = 0;
        private const uint INPUT_KEYBOARD = 1;

        private const uint MOUSEEVENTF_MOVE = 0x0001;
        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
        private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
        private const uint MOUSEEVENTF_WHEEL = 0x0800;
        private const uint MOUSEEVENTF_HWHEEL = 0x1000;
        private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
        private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

        private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint KEYEVENTF_UNICODE = 0x0004;

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct INPUTUNION
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public INPUTUNION u;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint uCode, uint uMapType);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int X, int Y);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetThreadDesktop(IntPtr hDesktop);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseDesktop(IntPtr hDesktop);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool GetUserObjectInformationW(IntPtr hObj, int nIndex, byte[] pvInfo, int nLength, out int lpnLengthNeeded);

        [ThreadStatic]
        private static string _threadDesktopName;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        public static bool TryGetNormalizedCursor(out ushort nx, out ushort ny)
        {
            nx = 32768; ny = 32768;
            EnsureInputDesktop();
            POINT pt;
            if (!GetCursorPos(out pt)) return false;
            int sw = Math.Max(2, GetSystemMetrics(0));
            int sh = Math.Max(2, GetSystemMetrics(1));
            int cx = Math.Max(0, Math.Min(sw - 1, pt.X));
            int cy = Math.Max(0, Math.Min(sh - 1, pt.Y));
            nx = (ushort)((long)cx * 65535L / (sw - 1));
            ny = (ushort)((long)cy * 65535L / (sh - 1));
            return true;
        }

        private static string ReadDesktopName(IntPtr hDesk)
        {
            try
            {
                byte[] buf = new byte[256];
                int needed;
                if (GetUserObjectInformationW(hDesk, 2, buf, buf.Length, out needed) && needed >= 2)
                {
                    return Encoding.Unicode.GetString(buf, 0, Math.Min(buf.Length, needed)).TrimEnd('\0');
                }
            }
            catch { }
            return "";
        }

        private static void EnsureInputDesktop()
        {
            try
            {
                IntPtr hDesk = OpenInputDesktop(0, false, 0x01FF);
                if (hDesk != IntPtr.Zero)
                {
                    try
                    {
                        string name = ReadDesktopName(hDesk);
                        if (!string.Equals(name, _threadDesktopName, StringComparison.OrdinalIgnoreCase))
                        {
                            if (SetThreadDesktop(hDesk))
                            {
                                _threadDesktopName = name;
                            }
                        }
                    }
                    finally
                    {
                        CloseDesktop(hDesk);
                    }
                }
            }
            catch { }
        }

        private static uint SafeSendInput(uint count, INPUT[] inputs)
        {
            EnsureInputDesktop();
            int cbSize = Marshal.SizeOf(typeof(INPUT));
            return SendInput(count, inputs, cbSize);
        }

        public static void HandleInputPacket(byte[] payload, int offset, int length)
        {
            if (payload == null || length < 1) return;
            byte sub = payload[offset];

            switch (sub)
            {
                case Protocol.INPUT_MOUSE_MOVE_ABS:
                    if (length >= 5)
                    {
                        ushort nx = Protocol.ReadU16(payload, offset + 1);
                        ushort ny = Protocol.ReadU16(payload, offset + 3);
                        MouseMoveAbs(nx, ny);
                    }
                    break;

                case Protocol.INPUT_MOUSE_MOVE_REL:
                    if (length >= 5)
                    {
                        short dx = Protocol.ReadI16(payload, offset + 1);
                        short dy = Protocol.ReadI16(payload, offset + 3);
                        MouseMoveRel(dx, dy);
                    }
                    break;

                case Protocol.INPUT_MOUSE_BTN:
                    if (length >= 3)
                    {
                        byte btn = payload[offset + 1];
                        bool down = payload[offset + 2] != 0;
                        MouseButton(btn, down);
                    }
                    break;

                case Protocol.INPUT_MOUSE_WHEEL:
                    if (length >= 5)
                    {
                        short dy = Protocol.ReadI16(payload, offset + 1);
                        short dx = Protocol.ReadI16(payload, offset + 3);
                        MouseWheel(dy, dx);
                    }
                    break;

                case Protocol.INPUT_KEY_VK:
                    if (length >= 5)
                    {
                        ushort vk = Protocol.ReadU16(payload, offset + 1);
                        bool down = payload[offset + 3] != 0;
                        bool extended = (payload[offset + 4] & 1) != 0;
                        KeyVk(vk, down, extended);
                    }
                    break;

                case Protocol.INPUT_KEY_UNICODE:
                    if (length >= 3)
                    {
                        ushort byteLen = Protocol.ReadU16(payload, offset + 1);
                        if (length >= 3 + byteLen && byteLen > 0)
                        {
                            string text = Encoding.Unicode.GetString(payload, offset + 3, byteLen);
                            SendUnicodeString(text);
                        }
                    }
                    break;

                case Protocol.INPUT_COMBO:
                    if (length >= 2)
                    {
                        int count = payload[offset + 1];
                        if (count > 0 && count <= 8 && length >= 2 + count * 2)
                        {
                            ushort[] vks = new ushort[count];
                            for (int i = 0; i < count; i++)
                            {
                                vks[i] = Protocol.ReadU16(payload, offset + 2 + i * 2);
                            }
                            SendCombo(vks);
                        }
                    }
                    break;
            }
        }

        public static void MouseMoveAbs(ushort nx, ushort ny)
        {
            var inp = new INPUT[1];
            inp[0].type = INPUT_MOUSE;
            inp[0].u.mi.dx = nx;
            inp[0].u.mi.dy = ny;
            inp[0].u.mi.dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE;
            if (SafeSendInput(1, inp) == 0)
            {
                int sw = Math.Max(1, GetSystemMetrics(0));
                int sh = Math.Max(1, GetSystemMetrics(1));
                SetCursorPos((int)((long)nx * (sw - 1) / 65535L), (int)((long)ny * (sh - 1) / 65535L));
            }
        }

        public static void MouseMoveRel(short dx, short dy)
        {
            // Pixel-exact 1:1 linear movement (bypasses Windows EPP mouse acceleration leaps so remote trackpad + zoom feel silky smooth!)
            EnsureInputDesktop();
            POINT pt;
            if (GetCursorPos(out pt))
            {
                int sw = Math.Max(2, GetSystemMetrics(0));
                int sh = Math.Max(2, GetSystemMetrics(1));
                int tx = Math.Max(0, Math.Min(sw - 1, pt.X + dx));
                int ty = Math.Max(0, Math.Min(sh - 1, pt.Y + dy));
                ushort nx = (ushort)((long)tx * 65535L / (sw - 1));
                ushort ny = (ushort)((long)ty * 65535L / (sh - 1));
                var inp = new INPUT[1];
                inp[0].type = INPUT_MOUSE;
                inp[0].u.mi.dx = nx;
                inp[0].u.mi.dy = ny;
                inp[0].u.mi.dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE;
                if (SafeSendInput(1, inp) == 0)
                {
                    SetCursorPos(tx, ty);
                }
                return;
            }

            var rel = new INPUT[1];
            rel[0].type = INPUT_MOUSE;
            rel[0].u.mi.dx = dx;
            rel[0].u.mi.dy = dy;
            rel[0].u.mi.dwFlags = MOUSEEVENTF_MOVE;
            SafeSendInput(1, rel);
        }

        public static void MouseButton(byte btn, bool down)
        {
            uint flag = 0;
            if (btn == 0) flag = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP;
            else if (btn == 1) flag = down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP;
            else if (btn == 2) flag = down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP;
            if (flag == 0) return;

            var inp = new INPUT[1];
            inp[0].type = INPUT_MOUSE;
            inp[0].u.mi.dwFlags = flag;
            SafeSendInput(1, inp);
        }

        public static void MouseWheel(short dy, short dx)
        {
            if (dy != 0)
            {
                var inp = new INPUT[1];
                inp[0].type = INPUT_MOUSE;
                inp[0].u.mi.dwFlags = MOUSEEVENTF_WHEEL;
                inp[0].u.mi.mouseData = unchecked((uint)(int)dy);
                SafeSendInput(1, inp);
            }
            if (dx != 0)
            {
                var inp = new INPUT[1];
                inp[0].type = INPUT_MOUSE;
                inp[0].u.mi.dwFlags = MOUSEEVENTF_HWHEEL;
                inp[0].u.mi.mouseData = unchecked((uint)(int)dx);
                SafeSendInput(1, inp);
            }
        }

        private static bool IsExtendedVk(ushort vk)
        {
            return vk == 0x21 || vk == 0x22 || vk == 0x23 || vk == 0x24 || // PgUp, PgDn, End, Home
                   vk == 0x25 || vk == 0x26 || vk == 0x27 || vk == 0x28 || // Arrows
                   vk == 0x2C ||                                           // PrintScreen
                   vk == 0x2D || vk == 0x2E ||                             // Ins, Del
                   vk == 0x5B || vk == 0x5C ||                             // LWin, RWin
                   vk == 0xA3 || vk == 0xA5;                               // RCtrl, RAlt
        }

        public static void KeyVk(ushort vk, bool down, bool extended)
        {
            uint flags = 0;
            if (!down) flags |= KEYEVENTF_KEYUP;
            if (extended || IsExtendedVk(vk)) flags |= KEYEVENTF_EXTENDEDKEY;

            var inp = new INPUT[1];
            inp[0].type = INPUT_KEYBOARD;
            inp[0].u.ki.wVk = vk;
            inp[0].u.ki.wScan = (ushort)MapVirtualKey(vk, 0);
            inp[0].u.ki.dwFlags = flags;
            SafeSendInput(1, inp);
        }

        public static void SendUnicodeString(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            var inputs = new INPUT[text.Length * 2];
            int idx = 0;
            for (int i = 0; i < text.Length; i++)
            {
                ushort ch = text[i];
                if (ch == '\n')
                {
                    inputs[idx].type = INPUT_KEYBOARD;
                    inputs[idx].u.ki.wVk = 0x0D; // VK_RETURN
                    inputs[idx].u.ki.wScan = (ushort)MapVirtualKey(0x0D, 0);
                    idx++;
                    inputs[idx].type = INPUT_KEYBOARD;
                    inputs[idx].u.ki.wVk = 0x0D;
                    inputs[idx].u.ki.wScan = (ushort)MapVirtualKey(0x0D, 0);
                    inputs[idx].u.ki.dwFlags = KEYEVENTF_KEYUP;
                    idx++;
                    continue;
                }
                inputs[idx].type = INPUT_KEYBOARD;
                inputs[idx].u.ki.wVk = 0;
                inputs[idx].u.ki.wScan = ch;
                inputs[idx].u.ki.dwFlags = KEYEVENTF_UNICODE;
                idx++;

                inputs[idx].type = INPUT_KEYBOARD;
                inputs[idx].u.ki.wVk = 0;
                inputs[idx].u.ki.wScan = ch;
                inputs[idx].u.ki.dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP;
                idx++;
            }
            SafeSendInput((uint)idx, inputs);
        }

        public static void SendCombo(ushort[] vks)
        {
            var inputs = new INPUT[vks.Length * 2];
            int idx = 0;
            for (int i = 0; i < vks.Length; i++)
            {
                inputs[idx].type = INPUT_KEYBOARD;
                inputs[idx].u.ki.wVk = vks[i];
                inputs[idx].u.ki.wScan = (ushort)MapVirtualKey(vks[i], 0);
                inputs[idx].u.ki.dwFlags = IsExtendedVk(vks[i]) ? KEYEVENTF_EXTENDEDKEY : 0;
                idx++;
            }
            for (int i = vks.Length - 1; i >= 0; i--)
            {
                inputs[idx].type = INPUT_KEYBOARD;
                inputs[idx].u.ki.wVk = vks[i];
                inputs[idx].u.ki.wScan = (ushort)MapVirtualKey(vks[i], 0);
                inputs[idx].u.ki.dwFlags = KEYEVENTF_KEYUP | (IsExtendedVk(vks[i]) ? KEYEVENTF_EXTENDEDKEY : 0);
                idx++;
            }
            SafeSendInput((uint)idx, inputs);
        }
    }
}
