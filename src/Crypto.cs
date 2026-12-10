using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace DiskDuplicator
{
    /// <summary>AES-256-GCM through Windows CNG (bcrypt.dll). One instance per thread.</summary>
    internal sealed unsafe class AesGcm : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct AuthInfo
        {
            public int cbSize; public int dwInfoVersion;
            public byte* pbNonce; public int cbNonce;
            public byte* pbAuthData; public int cbAuthData;
            public byte* pbTag; public int cbTag;
            public byte* pbMacContext; public int cbMacContext;
            public int cbAAD; public long cbData; public int dwFlags;
        }

        [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
        static extern int BCryptOpenAlgorithmProvider(out IntPtr h, string alg, string impl, int flags);
        [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
        static extern int BCryptSetProperty(IntPtr h, string prop, byte[] val, int cb, int flags);
        [DllImport("bcrypt.dll")]
        static extern int BCryptGenerateSymmetricKey(IntPtr hAlg, out IntPtr hKey, IntPtr obj, int cbObj, byte[] secret, int cbSecret, int flags);
        [DllImport("bcrypt.dll")]
        static extern int BCryptEncrypt(IntPtr hKey, byte* input, int cbInput, AuthInfo* info, IntPtr iv, int cbIv, byte* output, int cbOutput, out int result, int flags);
        [DllImport("bcrypt.dll")]
        static extern int BCryptDecrypt(IntPtr hKey, byte* input, int cbInput, AuthInfo* info, IntPtr iv, int cbIv, byte* output, int cbOutput, out int result, int flags);
        [DllImport("bcrypt.dll")]
        static extern int BCryptDestroyKey(IntPtr hKey);
        [DllImport("bcrypt.dll")]
        static extern int BCryptCloseAlgorithmProvider(IntPtr h, int flags);

        public const int TagSize = 16;
        public const int NonceSize = 12;
        IntPtr hAlg, hKey;

        public AesGcm(byte[] key)
        {
            Check(BCryptOpenAlgorithmProvider(out hAlg, "AES", null, 0));
            byte[] mode = Encoding.Unicode.GetBytes("ChainingModeGCM\0");
            Check(BCryptSetProperty(hAlg, "ChainingMode", mode, mode.Length, 0));
            Check(BCryptGenerateSymmetricKey(hAlg, out hKey, IntPtr.Zero, 0, key, key.Length, 0));
        }

        static void Check(int status)
        {
            if (status != 0) throw new CryptographicException("CNG error 0x" + status.ToString("X8"));
        }

        public void Encrypt(byte[] nonce, byte[] aad, byte[] input, int inOff, int len, byte[] output, int outOff, byte[] tag, int tagOff)
        {
            fixed (byte* pn = nonce, pa = aad, pi = input, po = output, pt = tag)
            {
                AuthInfo info = new AuthInfo();
                info.cbSize = sizeof(AuthInfo); info.dwInfoVersion = 1;
                info.pbNonce = pn; info.cbNonce = NonceSize;
                info.pbAuthData = pa; info.cbAuthData = aad.Length;
                info.pbTag = pt + tagOff; info.cbTag = TagSize;
                int res;
                Check(BCryptEncrypt(hKey, pi + inOff, len, &info, IntPtr.Zero, 0, po + outOff, len, out res, 0));
            }
        }

        public bool Decrypt(byte[] nonce, byte[] aad, byte[] input, int inOff, int len, byte[] output, int outOff, byte[] tag)
        {
            fixed (byte* pn = nonce, pa = aad, pi = input, po = output, pt = tag)
            {
                AuthInfo info = new AuthInfo();
                info.cbSize = sizeof(AuthInfo); info.dwInfoVersion = 1;
                info.pbNonce = pn; info.cbNonce = NonceSize;
                info.pbAuthData = pa; info.cbAuthData = aad.Length;
                info.pbTag = pt; info.cbTag = TagSize;
                int res;
                int status = BCryptDecrypt(hKey, pi + inOff, len, &info, IntPtr.Zero, 0, po + outOff, len, out res, 0);
                if (status == unchecked((int)0xC000A002)) return false;
                Check(status);
                return true;
            }
        }

        public void Dispose()
        {
            if (hKey != IntPtr.Zero) { BCryptDestroyKey(hKey); hKey = IntPtr.Zero; }
            if (hAlg != IntPtr.Zero) { BCryptCloseAlgorithmProvider(hAlg, 0); hAlg = IntPtr.Zero; }
        }
    }

    internal static class Kdf
    {
        public const int Iterations = 200000;

        /// <summary>
        /// The most iterations an image header may ask for: 10x what this version writes. The count sits in the plaintext header,
        /// so a damaged or crafted header could otherwise keep the key derivation busy for hours. 2,000,000 rounds take a few
        /// seconds, and leave room for a later version to raise the default without old versions refusing its images.
        /// </summary>
        public const int MaxIterations = 10 * Iterations;

        public static byte[] Derive(string password, byte[] salt, int iterations)
        {
            return Derive(password, salt, iterations, CancellationToken.None);
        }

        /// <summary>
        /// PBKDF2-HMAC-SHA256, one 32-byte block (RFC 8018), the same output as Rfc2898DeriveBytes. Written out so that it
        /// can be cancelled: Rfc2898DeriveBytes runs all iterations in one call.
        /// </summary>
        public static byte[] Derive(string password, byte[] salt, int iterations, CancellationToken cancel)
        {
            if (iterations < 1 || iterations > MaxIterations) throw new ArgumentOutOfRangeException("iterations");
            byte[] pwd = Encoding.UTF8.GetBytes(password);
            try
            {
                using (HMACSHA256 h = new HMACSHA256(pwd))
                {
                    byte[] first = new byte[salt.Length + 4];
                    Buffer.BlockCopy(salt, 0, first, 0, salt.Length);
                    first[first.Length - 1] = 1;        // block index 1, big-endian
                    byte[] u = h.ComputeHash(first);
                    byte[] t = (byte[])u.Clone();
                    for (int i = 1; i < iterations; i++)
                    {
                        if ((i & 4095) == 0) cancel.ThrowIfCancellationRequested();
                        byte[] next = h.ComputeHash(u);
                        Array.Clear(u, 0, u.Length);
                        u = next;
                        for (int j = 0; j < 32; j++) t[j] ^= u[j];
                    }
                    Array.Clear(u, 0, u.Length);
                    return t;
                }
            }
            finally { Array.Clear(pwd, 0, pwd.Length); }
        }

        /// <summary>
        /// Key-check value stored in the image header: HMAC-SHA256(key, "ddup-key-check"), first 16 bytes. It tells a wrong
        /// password apart from a damaged first record and reveals nothing about the key (HMAC is a PRF; the label is fixed).
        /// It gives an attacker no shortcut either: every password guess still costs the full PBKDF2 derivation.
        /// </summary>
        public static byte[] KeyCheck(byte[] key)
        {
            using (HMACSHA256 h = new HMACSHA256(key))
            {
                byte[] full = h.ComputeHash(Encoding.ASCII.GetBytes("ddup-key-check"));
                byte[] v = new byte[16];
                Buffer.BlockCopy(full, 0, v, 0, 16);
                return v;
            }
        }

#if VERIFYTEST
        /// <summary>T13, test builds only: the written-out PBKDF2 against Rfc2898DeriveBytes, its speed, and cancellation.</summary>
        public static int SelfTest(Action<string> log)
        {
            string failed = null;
            byte[] salt = Random(32);
            foreach (int n in new int[] { 1, 2, 3, 4095, 4096, 4097, 10000, Iterations })
            {
                foreach (string pw in new string[] { "s3cret pass", "пароль" })
                {
                    System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                    byte[] mine = Derive(pw, salt, n);
                    long tMine = sw.ElapsedMilliseconds; sw.Restart();
                    byte[] theirs;
                    using (Rfc2898DeriveBytes k = new Rfc2898DeriveBytes(Encoding.UTF8.GetBytes(pw), salt, n, HashAlgorithmName.SHA256)) theirs = k.GetBytes(32);
                    long tTheirs = sw.ElapsedMilliseconds;
                    bool same = mine.Length == 32;
                    for (int i = 0; i < 32 && same; i++) same = mine[i] == theirs[i];
                    if (n >= 10000) log("pbkdf2 " + n + ": " + tMine + " ms written out, " + tTheirs + " ms Rfc2898DeriveBytes");
                    if (!same && failed == null) failed = "selftest FAILED: pbkdf2 differs at " + n + " iterations";
                }
            }
            using (CancellationTokenSource cts = new CancellationTokenSource())
            {
                cts.Cancel();
                bool threw = false;
                try { Derive("x", salt, MaxIterations, cts.Token); }
                catch (OperationCanceledException) { threw = true; }
                if (!threw && failed == null) failed = "selftest FAILED: derivation not cancelled";
            }
            bool refused = false;
            try { Derive("x", salt, MaxIterations + 1); } catch (ArgumentOutOfRangeException) { refused = true; }
            if (!refused && failed == null) failed = "selftest FAILED: iteration bound not enforced";
            log(failed ?? "selftest OK");
            return failed == null ? 0 : 1;
        }
#endif

        public static byte[] Random(int n)
        {
            byte[] b = new byte[n];
            using (RandomNumberGenerator r = RandomNumberGenerator.Create()) r.GetBytes(b);
            return b;
        }
    }
}
