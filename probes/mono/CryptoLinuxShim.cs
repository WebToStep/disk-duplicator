// T-U04 probe: AES-256-GCM through OpenSSL 3 (libcrypto.so.3, EVP API) for Mono on Linux, behind the same API as the engine's
// AesGcm. Compiled with a copy of src\Crypto.cs in which make-probe-src.sh renamed the CNG class to BcryptAesGcm; this facade
// picks CNG on Windows and OpenSSL elsewhere, so the same image format is produced by both.
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace DiskDuplicator
{
    internal sealed class AesGcm : IDisposable
    {
        public const int TagSize = 16;
        public const int NonceSize = 12;
        readonly BcryptAesGcm win;
        readonly OpenSslAesGcm ossl;

        public AesGcm(byte[] key)
        {
            if (Path.DirectorySeparatorChar == '\\') win = new BcryptAesGcm(key);
            else ossl = new OpenSslAesGcm(key);
        }

        public void Encrypt(byte[] nonce, byte[] aad, byte[] input, int inOff, int len, byte[] output, int outOff, byte[] tag, int tagOff)
        {
            if (win != null) win.Encrypt(nonce, aad, input, inOff, len, output, outOff, tag, tagOff);
            else ossl.Encrypt(nonce, aad, input, inOff, len, output, outOff, tag, tagOff);
        }

        public bool Decrypt(byte[] nonce, byte[] aad, byte[] input, int inOff, int len, byte[] output, int outOff, byte[] tag)
        {
            return win != null ? win.Decrypt(nonce, aad, input, inOff, len, output, outOff, tag) : ossl.Decrypt(nonce, aad, input, inOff, len, output, outOff, tag);
        }

        public void Dispose()
        {
            if (win != null) win.Dispose();
            if (ossl != null) ossl.Dispose();
        }
    }

    /// <summary>AES-256-GCM, 12-byte nonce, 16-byte tag, through libcrypto's EVP interface. One instance per thread.</summary>
    internal sealed unsafe class OpenSslAesGcm : IDisposable
    {
        const string Lib = "libcrypto.so.3";
        const int EVP_CTRL_GCM_SET_IVLEN = 0x9, EVP_CTRL_GCM_GET_TAG = 0x10, EVP_CTRL_GCM_SET_TAG = 0x11;

        [DllImport(Lib)] static extern IntPtr EVP_CIPHER_CTX_new();
        [DllImport(Lib)] static extern void EVP_CIPHER_CTX_free(IntPtr ctx);
        [DllImport(Lib)] static extern IntPtr EVP_aes_256_gcm();
        [DllImport(Lib)] static extern int EVP_EncryptInit_ex(IntPtr ctx, IntPtr cipher, IntPtr engine, byte* key, byte* iv);
        [DllImport(Lib)] static extern int EVP_DecryptInit_ex(IntPtr ctx, IntPtr cipher, IntPtr engine, byte* key, byte* iv);
        [DllImport(Lib)] static extern int EVP_EncryptUpdate(IntPtr ctx, byte* output, out int outLen, byte* input, int inLen);
        [DllImport(Lib)] static extern int EVP_DecryptUpdate(IntPtr ctx, byte* output, out int outLen, byte* input, int inLen);
        [DllImport(Lib)] static extern int EVP_EncryptFinal_ex(IntPtr ctx, byte* output, out int outLen);
        [DllImport(Lib)] static extern int EVP_DecryptFinal_ex(IntPtr ctx, byte* output, out int outLen);
        [DllImport(Lib)] static extern int EVP_CIPHER_CTX_ctrl(IntPtr ctx, int type, int arg, byte* ptr);

        readonly byte[] key;
        IntPtr ctx;

        public OpenSslAesGcm(byte[] key)
        {
            if (key.Length != 32) throw new CryptographicException("AES-256 needs a 32-byte key");
            this.key = (byte[])key.Clone();
            ctx = EVP_CIPHER_CTX_new();
            if (ctx == IntPtr.Zero) throw new CryptographicException("EVP_CIPHER_CTX_new failed");
        }

        static void Check(int ok, string what) { if (ok != 1) throw new CryptographicException("OpenSSL " + what + " failed"); }

        public void Encrypt(byte[] nonce, byte[] aad, byte[] input, int inOff, int len, byte[] output, int outOff, byte[] tag, int tagOff)
        {
            fixed (byte* pk = key, pn = nonce, pa = aad, pi = input, po = output, pt = tag)
            {
                int n;
                Check(EVP_EncryptInit_ex(ctx, EVP_aes_256_gcm(), IntPtr.Zero, null, null), "EncryptInit");
                Check(EVP_CIPHER_CTX_ctrl(ctx, EVP_CTRL_GCM_SET_IVLEN, AesGcm.NonceSize, null), "SET_IVLEN");
                Check(EVP_EncryptInit_ex(ctx, IntPtr.Zero, IntPtr.Zero, pk, pn), "EncryptInit key");
                if (aad.Length > 0) Check(EVP_EncryptUpdate(ctx, null, out n, pa, aad.Length), "EncryptUpdate aad");
                if (len > 0) Check(EVP_EncryptUpdate(ctx, po + outOff, out n, pi + inOff, len), "EncryptUpdate");
                Check(EVP_EncryptFinal_ex(ctx, po + outOff + len, out n), "EncryptFinal");
                Check(EVP_CIPHER_CTX_ctrl(ctx, EVP_CTRL_GCM_GET_TAG, AesGcm.TagSize, pt + tagOff), "GET_TAG");
            }
        }

        public bool Decrypt(byte[] nonce, byte[] aad, byte[] input, int inOff, int len, byte[] output, int outOff, byte[] tag)
        {
            fixed (byte* pk = key, pn = nonce, pa = aad, pi = input, po = output, pt = tag)
            {
                int n;
                Check(EVP_DecryptInit_ex(ctx, EVP_aes_256_gcm(), IntPtr.Zero, null, null), "DecryptInit");
                Check(EVP_CIPHER_CTX_ctrl(ctx, EVP_CTRL_GCM_SET_IVLEN, AesGcm.NonceSize, null), "SET_IVLEN");
                Check(EVP_DecryptInit_ex(ctx, IntPtr.Zero, IntPtr.Zero, pk, pn), "DecryptInit key");
                if (aad.Length > 0) Check(EVP_DecryptUpdate(ctx, null, out n, pa, aad.Length), "DecryptUpdate aad");
                if (len > 0) Check(EVP_DecryptUpdate(ctx, po + outOff, out n, pi + inOff, len), "DecryptUpdate");
                Check(EVP_CIPHER_CTX_ctrl(ctx, EVP_CTRL_GCM_SET_TAG, AesGcm.TagSize, pt), "SET_TAG");
                if (EVP_DecryptFinal_ex(ctx, po + outOff + len, out n) != 1)
                {
                    Array.Clear(output, outOff, len);        // like CNG: nothing usable leaves a failed authentication
                    return false;
                }
                return true;
            }
        }

        public void Dispose()
        {
            if (ctx != IntPtr.Zero) { EVP_CIPHER_CTX_free(ctx); ctx = IntPtr.Zero; }
            Array.Clear(key, 0, key.Length);
        }
    }
}
