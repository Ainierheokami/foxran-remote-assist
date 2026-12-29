// 和服务器之间的加密。钥匙从配对码来，中间的代理、中继、CDN 看不到内容，也造不出能用的命令。约定在 docs/protocol.md「零」。
using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace FoxranAssist
{
    /// <summary>解不开：钥匙不对，或者路上被改过。</summary>
    public class Forged : Exception
    {
        public Forged() : base("验证没有通过") { }
    }

    public static class Seal
    {
        public const int Version = 3;

        public static byte[] Stretch(string code)
        {
            using (var slow = new Rfc2898DeriveBytes(Encoding.ASCII.GetBytes(code), Encoding.ASCII.GetBytes("foxran-assist/3"), 200000, HashAlgorithmName.SHA256)) return slow.GetBytes(32);
        }

        public static byte[] Sub(byte[] key, string label) { using (var mac = new HMACSHA256(key)) return mac.ComputeHash(Encoding.UTF8.GetBytes(label)); }
        public static string Tag(byte[] key) { return Hex(Sub(key, "tag").Take(16).ToArray()); }
        /// <summary>JSON 后面补空格，凑成 256 字节的整数倍，不让人从长短猜内容。</summary>
        public static string Even(string json) { return json + new string(' ', (256 - Encoding.UTF8.GetByteCount(json) % 256) % 256); }
        public static string Hex(byte[] data) { return string.Concat(data.Select(one => one.ToString("x2"))); }
        public static byte[] Random(int count) { var made = new byte[count]; using (var dice = RandomNumberGenerator.Create()) dice.GetBytes(made); return made; }

        /// <summary>这次连接用的临时钥匙，用完就丢：配对码以后漏了，录下来的内容也解不开。</summary>
        public sealed class Fresh : IDisposable
        {
            readonly ECDiffieHellman mine = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            public readonly string Public;

            public Fresh()
            {
                ECPoint at = mine.ExportParameters(false).Q;
                Public = Convert.ToBase64String(new byte[] { 4 }.Concat(at.X).Concat(at.Y).ToArray());
            }

            /// <summary>收到服务器的公钥，算出这次连接的总钥匙。</summary>
            public byte[] Agree(byte[] key, string theirs)
            {
                byte[] point;
                try { point = Convert.FromBase64String(theirs); }
                catch (FormatException) { throw new Forged(); }
                if (point.Length != 65 || point[0] != 4 || !OnCurve(point)) throw new Forged();
                try
                {
                    var their = new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = point.Skip(1).Take(32).ToArray(), Y = point.Skip(33).ToArray() } };
                    using (ECDiffieHellman other = ECDiffieHellman.Create(their))
                    using (ECDiffieHellmanPublicKey open = other.PublicKey)
                        return Sub(key, "session|" + Public + "|" + theirs + "|" + Hex(mine.DeriveKeyFromHash(open, HashAlgorithmName.SHA256)));
                }
                catch (CryptographicException) { throw new Forged(); }
            }

            /// <summary>y² = x³ - 3x + b。Windows 不一定替我们查，不在曲线上的点会漏出私钥。</summary>
            static bool OnCurve(byte[] point)
            {
                BigInteger p = Big("FFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF"), b = Big("5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B");
                BigInteger x = Big(Hex(point.Skip(1).Take(32).ToArray())), y = Big(Hex(point.Skip(33).ToArray()));
                return x < p && y < p && (y * y - (x * x * x - 3 * x + b)) % p == 0;
            }
            static BigInteger Big(string hex) { return BigInteger.Parse("0" + hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture); }

            public void Dispose() { mine.Dispose(); }
        }
    }

    /// <summary>一把钥匙的加解密。同一个可以几处同时用。</summary>
    public sealed class SealedBox
    {
        readonly byte[] enc, mac;
        public SealedBox(byte[] key) { enc = Seal.Sub(key, "enc"); mac = Seal.Sub(key, "mac"); }

        byte[] Sum(byte[] aad, byte[] data, int length)
        {
            using (var sum = new HMACSHA256(mac))
            {
                byte[] size = { (byte)(aad.Length >> 24), (byte)(aad.Length >> 16), (byte)(aad.Length >> 8), (byte)aad.Length };
                sum.TransformBlock(size, 0, 4, null, 0);
                sum.TransformBlock(aad, 0, aad.Length, null, 0);
                sum.TransformFinalBlock(data, 0, length);
                return sum.Hash;
            }
        }

        public byte[] Close(byte[] aad, byte[] plain, int length)
        {
            byte[] iv = Seal.Random(16), done;
            using (var aes = new AesCng { Key = enc, IV = iv, Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7 })
            using (ICryptoTransform way = aes.CreateEncryptor())
            {
                byte[] body = way.TransformFinalBlock(plain, 0, length);
                done = new byte[16 + body.Length + 32];
                Buffer.BlockCopy(iv, 0, done, 0, 16);
                Buffer.BlockCopy(body, 0, done, 16, body.Length);
            }
            Buffer.BlockCopy(Sum(aad, done, done.Length - 32), 0, done, done.Length - 32, 32);
            return done;
        }

        public byte[] Open(byte[] aad, byte[] data)
        {
            if (data.Length < 64 || data.Length % 16 != 0) throw new Forged();
            byte[] sum = Sum(aad, data, data.Length - 32);
            int off = 0;
            for (int i = 0; i < 32; i++) off |= sum[i] ^ data[data.Length - 32 + i];
            if (off != 0) throw new Forged();  // 先核对再解密
            var iv = new byte[16];
            Buffer.BlockCopy(data, 0, iv, 0, 16);
            using (var aes = new AesCng { Key = enc, IV = iv, Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7 })
            using (ICryptoTransform way = aes.CreateDecryptor())
                return way.TransformFinalBlock(data, 16, data.Length - 48);
        }

        public string CloseText(string aad, string plain)
        {
            byte[] data = Encoding.UTF8.GetBytes(Seal.Even(plain));
            return Convert.ToBase64String(Close(Encoding.UTF8.GetBytes(aad), data, data.Length));
        }

        public string OpenText(string aad, string box)
        {
            try { return Encoding.UTF8.GetString(Open(Encoding.UTF8.GetBytes(aad), Convert.FromBase64String(box))); }
            catch (FormatException) { throw new Forged(); }
        }
    }

    /// <summary>一条实时连接。两个方向各数各的，少一条、多一条、换了顺序都解不开。</summary>
    public sealed class Channel
    {
        readonly SealedBox up, down;
        long sent, got;

        public Channel(byte[] link, string sid, string id, string a, string b)
        {
            byte[] key = Seal.Sub(link, "live");
            string both = sid + "|" + id + "|" + a + "|" + b;
            up = new SealedBox(Seal.Sub(key, "up|" + both));
            down = new SealedBox(Seal.Sub(key, "down|" + both));
        }

        static byte[] Count(long number)
        {
            byte[] made = BitConverter.GetBytes(number);
            Array.Reverse(made);
            return made;
        }

        /// <summary>要按发送的顺序调。kind：0 是 JSON，1 是画面。</summary>
        public byte[] Close(byte kind, byte[] data, int length)
        {
            var plain = new byte[length + 1];
            plain[0] = kind;
            Buffer.BlockCopy(data, 0, plain, 1, length);
            return up.Close(Count(sent++), plain, plain.Length);
        }

        public byte[] Open(byte[] data) { return down.Open(Count(got++), data); }
    }
}
