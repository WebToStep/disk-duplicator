// T-U04 probe, question 5: the same AES-256-GCM and PBKDF2 results on Windows (CNG, .NET Framework) and Linux (OpenSSL, Mono).
//   CryptoVectors.exe make  <file>    writes the vectors computed here (run on Windows)
//   CryptoVectors.exe check <file>    recomputes them here, decrypts the ciphertexts from the file, compares (run on Linux)
// Build (C# 5): csc /nologo /unsafe /target:exe /out:CryptoVectors.exe CryptoVectors.cs CryptoLinuxShim.cs <patched copy of src\Crypto.cs>
// The copy of Crypto.cs comes from make-probe-src.sh (its AesGcm renamed to BcryptAesGcm); the engine's Kdf is used unchanged.
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using DiskDuplicator;

internal static class CryptoVectors
{
    static byte[] Bytes(int n, int seed) { byte[] b = new byte[n]; for (int i = 0; i < n; i++) b[i] = (byte)(i * 31 + seed * 7 + (i >> 8)); return b; }
    static string Hex(byte[] b) { StringBuilder sb = new StringBuilder(b.Length * 2); foreach (byte x in b) sb.Append(x.ToString("x2")); return sb.ToString(); }
    static byte[] Unhex(string s) { byte[] b = new byte[s.Length / 2]; for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(s.Substring(2 * i, 2), 16); return b; }
    static string Sha(byte[] b) { using (SHA256 h = SHA256.Create()) return Hex(h.ComputeHash(b)); }

    static readonly int[] Lengths = { 0, 1, 15, 16, 17, 4096, 1048579 };
    static readonly int[] AadLengths = { 0, 13, 64 };

    // One line per vector: kind, parameters, results. Small ciphertexts are written whole, so "check" can decrypt them.
    static List<string> Compute()
    {
        List<string> lines = new List<string>();
        byte[] key = Bytes(32, 1);
        using (AesGcm g = new AesGcm(key))
        {
            foreach (int len in Lengths)
                foreach (int aadLen in AadLengths)
                {
                    byte[] nonce = Bytes(AesGcm.NonceSize, len + aadLen);
                    byte[] aad = Bytes(aadLen, 3);
                    byte[] pt = Bytes(len, 5);
                    byte[] ct = new byte[len];
                    byte[] tag = new byte[AesGcm.TagSize];
                    g.Encrypt(nonce, aad, pt, 0, len, ct, 0, tag, 0);
                    lines.Add("gcm " + len + " " + aadLen + " " + Hex(tag) + " " + (len <= 4096 ? Hex(ct) : "sha256:" + Sha(ct)));
                }
        }
        foreach (string pw in new string[] { "s3cret pass", "\u043f\u0430\u0440\u043e\u043b\u044c" })
            foreach (int n in new int[] { 1, 4096, Kdf.Iterations })
            {
                byte[] salt = Bytes(32, n);
                byte[] mine = Kdf.Derive(pw, salt, n);
                byte[] theirs;
                using (Rfc2898DeriveBytes k = new Rfc2898DeriveBytes(Encoding.UTF8.GetBytes(pw), salt, n, HashAlgorithmName.SHA256)) theirs = k.GetBytes(32);
                lines.Add("pbkdf2 " + Hex(Encoding.UTF8.GetBytes(pw)) + " " + n + " " + Hex(mine) + " " + Hex(theirs) + " " + Hex(Kdf.KeyCheck(mine)));
            }
        return lines;
    }

    static int Main(string[] args)
    {
        string runtime = Type.GetType("Mono.Runtime") != null ? "Mono" : ".NET Framework";
        Console.WriteLine("runtime: " + runtime + ", AES-GCM through " + (Path.DirectorySeparatorChar == '\\' ? "CNG (bcrypt.dll)" : "OpenSSL (libcrypto.so.3)"));
        if (args.Length != 2) { Console.WriteLine("usage: CryptoVectors make|check <file>"); return 2; }
        List<string> here = Compute();
        if (args[0] == "make")
        {
            File.WriteAllLines(args[1], here.ToArray());
            Console.WriteLine(here.Count + " vectors written");
            return 0;
        }
        string[] there = File.ReadAllLines(args[1]);
        int fails = 0, decrypted = 0;
        for (int i = 0; i < here.Count; i++)
        {
            bool same = i < there.Length && there[i] == here[i];
            string[] f = here[i].Split(' ');
            if (f[0] == "pbkdf2" && f[3] != f[4]) { same = false; Console.WriteLine("FAIL  pbkdf2 written out differs from Rfc2898DeriveBytes here: " + here[i]); }
            if (!same) { fails++; Console.WriteLine("FAIL  line " + (i + 1) + "\n  there: " + (i < there.Length ? there[i] : "(none)") + "\n  here:  " + here[i]); }
        }
        // Decrypt the other side's ciphertexts with this side's implementation, and check that a changed tag is refused.
        byte[] key = Bytes(32, 1);
        using (AesGcm g = new AesGcm(key))
            foreach (string line in there)
            {
                string[] f = line.Split(' ');
                if (f[0] != "gcm" || f[4].StartsWith("sha256:")) continue;
                int len = int.Parse(f[1]), aadLen = int.Parse(f[2]);
                byte[] ct = Unhex(f[4]), tag = Unhex(f[3]), pt = new byte[len];
                bool ok = g.Decrypt(Bytes(AesGcm.NonceSize, len + aadLen), Bytes(aadLen, 3), ct, 0, len, pt, 0, tag);
                bool right = ok && Hex(pt) == Hex(Bytes(len, 5));
                tag[0] ^= 1;
                bool refused = !g.Decrypt(Bytes(AesGcm.NonceSize, len + aadLen), Bytes(aadLen, 3), ct, 0, len, new byte[len], 0, tag);
                if (!right || !refused) { fails++; Console.WriteLine("FAIL  decrypt " + len + "/" + aadLen + ": ok " + ok + ", plaintext right " + right + ", bad tag refused " + refused); }
                else decrypted++;
            }
        Console.WriteLine(here.Count + " vectors compared, " + decrypted + " foreign ciphertexts decrypted and tag-checked");
        Console.WriteLine(fails == 0 ? "crypto parity OK" : "crypto parity FAILED: " + fails);
        return fails == 0 ? 0 : 1;
    }
}
