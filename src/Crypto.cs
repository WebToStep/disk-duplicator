using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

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

        public static byte[] Derive(string password, byte[] salt, int iterations)
        {
            using (Rfc2898DeriveBytes k = new Rfc2898DeriveBytes(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256))
                return k.GetBytes(32);
        }

        public static byte[] Random(int n)
        {
            byte[] b = new byte[n];
            using (RandomNumberGenerator r = RandomNumberGenerator.Create()) r.GetBytes(b);
            return b;
        }
    }
}
