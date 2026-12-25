using System;
using System.Collections.Generic;
using System.Numerics;

namespace BcnWallet
{
    // The checksum inside a BCN address. walletd checks it for ordinary payments; the address of a payout from the hidden
    // layer is checked by nobody else, and coins sent to a mistyped one would be lost.
    // CryptoNote base58: blocks of 8 bytes as 11 characters; the last 4 bytes are the start of Keccak-256 of the rest.
    public static class BcnAddress
    {
        const string Alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
        static readonly int[] BlockChars = { 0, 2, 3, 5, 6, 7, 9, 10, 11 };     // characters for 0..8 bytes

        public static bool ChecksumOk(string a)
        {
            var d = Decode(a);
            if (d == null || d.Length < 64 + 1 + 4) return false;       // a tag, two keys, the checksum
            var body = new byte[d.Length - 4];
            Buffer.BlockCopy(d, 0, body, 0, body.Length);
            var h = Keccak256(body);
            for (int i = 0; i < 4; i++) if (h[i] != d[body.Length + i]) return false;
            return true;
        }

        static byte[] Decode(string a)
        {
            if (string.IsNullOrEmpty(a)) return null;
            var o = new List<byte>();
            for (int p = 0; p < a.Length; p += 11)
            {
                int n = Math.Min(11, a.Length - p), size = Array.IndexOf(BlockChars, n);
                if (size < 1) return null;
                BigInteger v = 0;
                for (int i = 0; i < n; i++)
                {
                    int x = Alphabet.IndexOf(a[p + i]);
                    if (x < 0) return null;
                    v = v * 58 + x;
                }
                if (v >= BigInteger.One << (8 * size)) return null;
                for (int i = size - 1; i >= 0; i--) o.Add((byte)(int)((v >> (8 * i)) & 255));
            }
            return o.ToArray();
        }

        // Keccak-256 with the original padding (0x01), as CryptoNote uses it; SHA3-256 differs.
        public static byte[] Keccak256(byte[] data)
        {
            const int rate = 136;
            var s = new ulong[25];
            var m = new byte[(data.Length / rate + 1) * rate];
            Buffer.BlockCopy(data, 0, m, 0, data.Length);
            m[data.Length] ^= 0x01;
            m[m.Length - 1] ^= 0x80;
            for (int p = 0; p < m.Length; p += rate)
            {
                for (int i = 0; i < rate / 8; i++) s[i] ^= BitConverter.ToUInt64(m, p + 8 * i);
                Permute(s);
            }
            var h = new byte[32];
            Buffer.BlockCopy(s, 0, h, 0, 32);
            return h;
        }

        static ulong Rol(ulong x, int n) { return n == 0 ? x : x << n | x >> (64 - n); }

        static void Permute(ulong[] s)
        {
            byte lfsr = 1;      // makes the round constants
            var c = new ulong[5];
            var row = new ulong[5];
            for (int round = 0; round < 24; round++)
            {
                for (int x = 0; x < 5; x++) c[x] = s[x] ^ s[x + 5] ^ s[x + 10] ^ s[x + 15] ^ s[x + 20];
                for (int x = 0; x < 5; x++)
                {
                    ulong d = c[(x + 4) % 5] ^ Rol(c[(x + 1) % 5], 1);
                    for (int y = 0; y < 25; y += 5) s[x + y] ^= d;
                }
                int px = 1, py = 0;
                ulong t = s[1];
                for (int k = 0; k < 24; k++)
                {
                    int ny = (2 * px + 3 * py) % 5;
                    px = py; py = ny;
                    ulong next = s[px + 5 * py];
                    s[px + 5 * py] = Rol(t, (k + 1) * (k + 2) / 2 % 64);
                    t = next;
                }
                for (int y = 0; y < 25; y += 5)
                {
                    Array.Copy(s, y, row, 0, 5);
                    for (int x = 0; x < 5; x++) s[y + x] = row[x] ^ (~row[(x + 1) % 5] & row[(x + 2) % 5]);
                }
                for (int j = 0; j < 7; j++)
                {
                    if ((lfsr & 1) != 0) s[0] ^= 1UL << ((1 << j) - 1);
                    lfsr = (byte)(lfsr << 1 ^ ((lfsr & 0x80) != 0 ? 0x71 : 0));
                }
            }
        }
    }
}
