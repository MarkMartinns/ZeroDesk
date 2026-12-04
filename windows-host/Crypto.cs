using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ZeroDeskHost
{
    public static class Crypto
    {
        public static byte[] RandomBytes(int count)
        {
            byte[] b = new byte[count];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(b);
            return b;
        }

        public static string NormalizeHostId(string hostId)
        {
            return (hostId ?? "").Trim().ToUpperInvariant();
        }

        public static string ComputeRendezvousTopic(string hostId)
        {
            string norm = NormalizeHostId(hostId);
            using (var hmac = new HMACSHA256(Encoding.UTF8.GetBytes("zerodesk-topic-v1")))
            {
                byte[] hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(norm));
                var sb = new StringBuilder("zd-", 27);
                for (int i = 0; i < 12; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        public static byte[] Sha256(byte[] data)
        {
            using (var sha = SHA256.Create()) return sha.ComputeHash(data);
        }

        public static byte[] Sha256String(string s)
        {
            return Sha256(Encoding.UTF8.GetBytes(s));
        }

        public static byte[] ComputeAuthHmac(string pin, byte[] serverNonce, byte[] clientNonce)
        {
            byte[] tag = Encoding.UTF8.GetBytes("ZD_AUTH_V1");
            byte[] msg = new byte[serverNonce.Length + clientNonce.Length + tag.Length];
            Buffer.BlockCopy(serverNonce, 0, msg, 0, serverNonce.Length);
            Buffer.BlockCopy(clientNonce, 0, msg, serverNonce.Length, clientNonce.Length);
            Buffer.BlockCopy(tag, 0, msg, serverNonce.Length + clientNonce.Length, tag.Length);

            using (var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(pin ?? "")))
            {
                return hmac.ComputeHash(msg);
            }
        }

        public static byte[] DeriveStreamKey(string pin, byte[] serverNonce, byte[] clientNonce)
        {
            byte[] tag = Encoding.UTF8.GetBytes("ZD_STREAM_KEY_V1");
            byte[] msg = new byte[serverNonce.Length + clientNonce.Length + tag.Length];
            Buffer.BlockCopy(serverNonce, 0, msg, 0, serverNonce.Length);
            Buffer.BlockCopy(clientNonce, 0, msg, serverNonce.Length, clientNonce.Length);
            Buffer.BlockCopy(tag, 0, msg, serverNonce.Length + clientNonce.Length, tag.Length);

            using (var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(pin ?? "")))
            {
                return hmac.ComputeHash(msg);
            }
        }

        public static bool ConstantTimeEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= (a[i] ^ b[i]);
            return diff == 0;
        }

        // Encrypt-then-MAC: Base64(IV[16] || AES-256-CBC(plaintext) || HMAC-SHA256(IV || ciphertext)[32])
        public static string EncryptSignaling(string plaintext, string hostId, string pin)
        {
            string norm = NormalizeHostId(hostId);
            byte[] encKey = Sha256String("enc:" + norm + ":" + pin + ":zerodesk-v1");
            byte[] macKey = Sha256String("mac:" + norm + ":" + pin + ":zerodesk-v1");
            byte[] iv = RandomBytes(16);
            byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);

            byte[] cipherBytes;
            using (var aes = new AesManaged())
            {
                aes.KeySize = 256;
                aes.BlockSize = 128;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = encKey;
                aes.IV = iv;
                using (var enc = aes.CreateEncryptor())
                {
                    cipherBytes = enc.TransformFinalBlock(plainBytes, 0, plainBytes.Length);
                }
            }

            byte[] ivAndCipher = new byte[16 + cipherBytes.Length];
            Buffer.BlockCopy(iv, 0, ivAndCipher, 0, 16);
            Buffer.BlockCopy(cipherBytes, 0, ivAndCipher, 16, cipherBytes.Length);

            byte[] mac;
            using (var hmac = new HMACSHA256(macKey))
            {
                mac = hmac.ComputeHash(ivAndCipher);
            }

            byte[] combined = new byte[ivAndCipher.Length + 32];
            Buffer.BlockCopy(ivAndCipher, 0, combined, 0, ivAndCipher.Length);
            Buffer.BlockCopy(mac, 0, combined, ivAndCipher.Length, 32);
            return Convert.ToBase64String(combined);
        }

        public static string DecryptSignaling(string base64Payload, string hostId, string pin)
        {
            try
            {
                byte[] combined = Convert.FromBase64String(base64Payload.Trim());
                if (combined.Length < 16 + 16 + 32) return null;

                string norm = NormalizeHostId(hostId);
                byte[] encKey = Sha256String("enc:" + norm + ":" + pin + ":zerodesk-v1");
                byte[] macKey = Sha256String("mac:" + norm + ":" + pin + ":zerodesk-v1");

                int dataLen = combined.Length - 32;
                byte[] ivAndCipher = new byte[dataLen];
                byte[] recvMac = new byte[32];
                Buffer.BlockCopy(combined, 0, ivAndCipher, 0, dataLen);
                Buffer.BlockCopy(combined, dataLen, recvMac, 0, 32);

                byte[] expectedMac;
                using (var hmac = new HMACSHA256(macKey))
                {
                    expectedMac = hmac.ComputeHash(ivAndCipher);
                }
                if (!ConstantTimeEquals(recvMac, expectedMac)) return null;

                byte[] iv = new byte[16];
                byte[] cipherBytes = new byte[dataLen - 16];
                Buffer.BlockCopy(ivAndCipher, 0, iv, 0, 16);
                Buffer.BlockCopy(ivAndCipher, 16, cipherBytes, 0, cipherBytes.Length);

                using (var aes = new AesManaged())
                {
                    aes.KeySize = 256;
                    aes.BlockSize = 128;
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.PKCS7;
                    aes.Key = encKey;
                    aes.IV = iv;
                    using (var dec = aes.CreateDecryptor())
                    {
                        byte[] plain = dec.TransformFinalBlock(cipherBytes, 0, cipherBytes.Length);
                        return Encoding.UTF8.GetString(plain);
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        // Fast RFC 7539 ChaCha20 XOR in-place (32-byte key, 64-bit nonce)
        public static void ChaCha20Xor(byte[] key32, ulong nonce64, byte[] data, int offset, int length)
        {
            uint[] state = new uint[16];
            uint[] working = new uint[16];
            byte[] block = new byte[64];

            state[0] = 0x61707865;
            state[1] = 0x3320646e;
            state[2] = 0x79622d32;
            state[3] = 0x6b206574;
            for (int i = 0; i < 8; i++)
            {
                state[4 + i] = (uint)(key32[i * 4] | (key32[i * 4 + 1] << 8) | (key32[i * 4 + 2] << 16) | (key32[i * 4 + 3] << 24));
            }
            state[12] = 1; // counter
            state[13] = 0;
            state[14] = (uint)(nonce64 & 0xFFFFFFFFUL);
            state[15] = (uint)(nonce64 >> 32);

            int pos = 0;
            while (pos < length)
            {
                Array.Copy(state, working, 16);
                for (int r = 0; r < 10; r++)
                {
                    QR(working, 0, 4, 8, 12);
                    QR(working, 1, 5, 9, 13);
                    QR(working, 2, 6, 10, 14);
                    QR(working, 3, 7, 11, 15);
                    QR(working, 0, 5, 10, 15);
                    QR(working, 1, 6, 11, 12);
                    QR(working, 2, 7, 8, 13);
                    QR(working, 3, 4, 9, 14);
                }
                for (int i = 0; i < 16; i++)
                {
                    uint v = working[i] + state[i];
                    block[i * 4] = (byte)v;
                    block[i * 4 + 1] = (byte)(v >> 8);
                    block[i * 4 + 2] = (byte)(v >> 16);
                    block[i * 4 + 3] = (byte)(v >> 24);
                }
                state[12]++;

                int n = Math.Min(64, length - pos);
                for (int i = 0; i < n; i++)
                {
                    data[offset + pos + i] ^= block[i];
                }
                pos += n;
            }
        }

        private static void QR(uint[] x, int a, int b, int c, int d)
        {
            x[a] += x[b]; x[d] ^= x[a]; x[d] = (x[d] << 16) | (x[d] >> 16);
            x[c] += x[d]; x[b] ^= x[c]; x[b] = (x[b] << 12) | (x[b] >> 20);
            x[a] += x[b]; x[d] ^= x[a]; x[d] = (x[d] << 8) | (x[d] >> 24);
            x[c] += x[d]; x[b] ^= x[c]; x[b] = (x[b] << 7) | (x[b] >> 25);
        }
    }
}
