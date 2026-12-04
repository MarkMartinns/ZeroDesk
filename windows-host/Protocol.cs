using System;

namespace ZeroDeskHost
{
    public static class Protocol
    {
        public static readonly byte[] MagicTcp = { (byte)'Z', (byte)'D', (byte)'0', (byte)'1' };

        // Message types (shared across TCP, WebSocket, and UDP)
        public const byte MSG_VIDEO = 0x01;       // H.264 Annex B frame (flags bit 0 = keyframe)
        public const byte MSG_AUDIO = 0x02;       // IMA-ADPCM 48kHz stereo audio block
        public const byte MSG_INPUT = 0x03;       // Mouse / keyboard input event
        public const byte MSG_CTRL = 0x04;        // Session control (quality, audio toggle, screen info)
        public const byte MSG_PING = 0x05;        // RTT ping (8-byte client timestamp ms)
        public const byte MSG_PONG = 0x06;        // RTT pong (echo 8-byte timestamp ms)
        public const byte MSG_AUTH_CHALLENGE = 0x10; // Server -> Client: 16-byte nonce + 2B width + 2B height + 1B fps + 1B audioEnabled
        public const byte MSG_AUTH_RESPONSE = 0x11;  // Client -> Server: 16-byte clientNonce + 32-byte HMAC + 4B sessionTokenReq
        public const byte MSG_AUTH_OK = 0x12;        // Server -> Client: 4B sessionToken + 2B screenW + 2B screenH + 2B encW + 2B encH + 1B fps + 1B audioOn
        public const byte MSG_AUTH_FAIL = 0x13;      // Server -> Client: invalid PIN
        public const byte MSG_REQ_IDR = 0x14;        // Client -> Server: request immediate H.264 keyframe
        public const byte MSG_UDP_PUNCH = 0x15;      // UDP hole punch packet
        public const byte MSG_UDP_ACK = 0x16;        // Reliable input ACK (4-byte seq)

        // Flags
        public const byte FLAG_KEYFRAME = 0x01;
        public const byte FLAG_ENCRYPTED = 0x02;

        // Input event subtypes (first byte of MSG_INPUT payload)
        public const byte INPUT_MOUSE_MOVE_ABS = 0x01; // uint16 nx (0..65535), uint16 ny (0..65535)
        public const byte INPUT_MOUSE_MOVE_REL = 0x02; // int16 dx, int16 dy
        public const byte INPUT_MOUSE_BTN = 0x03;      // byte btn (0=L,1=R,2=M), byte down (1/0)
        public const byte INPUT_MOUSE_WHEEL = 0x04;    // int16 dy, int16 dx
        public const byte INPUT_KEY_VK = 0x05;         // uint16 vk, byte down (1/0), byte flags (bit0=extended)
        public const byte INPUT_KEY_UNICODE = 0x06;    // uint16 utf16Length, UTF-16LE bytes (perfect for PT-BR accents!)
        public const byte INPUT_COMBO = 0x07;          // byte count, followed by count x uint16 vk (press all in order, release in reverse)
        public const byte INPUT_ANDROID_NAV = 0x08;    // byte action (0=BACK, 1=HOME, 2=RECENTS, 3=NOTIFICATIONS)

        // Control subtypes (first byte of MSG_CTRL payload)
        public const byte CTRL_SET_QUALITY = 0x01; // byte preset (0=Ultra 60fps 5Mbps, 1=Balanced 60fps 3Mbps, 2=Mobile 30fps 1.5Mbps 720p)
        public const byte CTRL_SET_AUDIO = 0x02;   // byte enabled (0/1)
        public const byte CTRL_SCREEN_INFO = 0x03; // uint16 screenW, uint16 screenH, uint16 encW, uint16 encH
        public const byte CTRL_CURSOR_POS = 0x04;  // uint16 normX (0..65535), uint16 normY (0..65535) for zoom-follow-mouse!
        public const byte CTRL_CLIPBOARD = 0x05;   // UTF-8 clipboard text payload (bidirectional sync Windows <-> Android!)

        public const int UDP_HEADER_SIZE = 16;
        public const int UDP_MAX_PAYLOAD = 1180; // safely below 1280 mobile/PPPoE MTU

        // Big-endian helpers
        public static void WriteU16(byte[] buf, int off, ushort v)
        {
            buf[off] = (byte)(v >> 8);
            buf[off + 1] = (byte)v;
        }

        public static void WriteI16(byte[] buf, int off, short v)
        {
            WriteU16(buf, off, (ushort)v);
        }

        public static void WriteU32(byte[] buf, int off, uint v)
        {
            buf[off] = (byte)(v >> 24);
            buf[off + 1] = (byte)(v >> 16);
            buf[off + 2] = (byte)(v >> 8);
            buf[off + 3] = (byte)v;
        }

        public static void WriteI64(byte[] buf, int off, long v)
        {
            WriteU32(buf, off, (uint)((ulong)v >> 32));
            WriteU32(buf, off + 4, (uint)v);
        }

        public static ushort ReadU16(byte[] buf, int off)
        {
            return (ushort)((buf[off] << 8) | buf[off + 1]);
        }

        public static short ReadI16(byte[] buf, int off)
        {
            return (short)ReadU16(buf, off);
        }

        public static uint ReadU32(byte[] buf, int off)
        {
            return ((uint)buf[off] << 24) | ((uint)buf[off + 1] << 16) | ((uint)buf[off + 2] << 8) | buf[off + 3];
        }

        public static long ReadI64(byte[] buf, int off)
        {
            return ((long)ReadU32(buf, off) << 32) | ReadU32(buf, off + 4);
        }

        // Stream framing (TCP & WebSocket): [msgType:1][flags:1][frameId:4][payloadLen:4][payload...]
        public static byte[] BuildStreamFrame(byte msgType, byte flags, uint frameId, byte[] payload, int offset, int length)
        {
            byte[] frame = new byte[10 + length];
            frame[0] = msgType;
            frame[1] = flags;
            WriteU32(frame, 2, frameId);
            WriteU32(frame, 6, (uint)length);
            if (length > 0 && payload != null)
            {
                Buffer.BlockCopy(payload, offset, frame, 10, length);
            }
            return frame;
        }

        public static byte[] BuildStreamFrame(byte msgType, byte flags, uint frameId, byte[] payload)
        {
            return BuildStreamFrame(msgType, flags, frameId, payload, 0, payload != null ? payload.Length : 0);
        }
    }
}
