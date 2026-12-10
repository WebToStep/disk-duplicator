using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace DiskDuplicator
{
    // ------------------------------------------------------------------------------------------
    //  .ddup image format, version 1
    //
    //  Header, 128 bytes, plaintext:
    //     0   8  magic  "DDUPIMG" 0x1A
    //     8   2  version (1)
    //    10   2  header size (128)
    //    12   4  flags: 1 = encrypted, 2 = compressed
    //    16   4  chunk size
    //    20   4  sector size of the source disk
    //    24   8  size of the source disk in bytes
    //    32  16  random image id
    //    48  32  PBKDF2 salt
    //    80   4  PBKDF2-HMAC-SHA256 iterations (1 .. Kdf.MaxIterations)
    //    84  16  key check (since 2.3.1, encrypted images only): HMAC-SHA256(key, "ddup-key-check")[0..16];
    //            all zeros = absent (images of older versions, and unencrypted images)
    //   100  28  reserved, zero
    //
    //  The key check lets the reader tell a wrong password ("Wrong password") from a damaged first record (the key is right but
    //  the record does not authenticate). It lives in bytes that older versions already wrote as zero and ignored on reading, so
    //  the version stays 1 and both directions keep working: older versions read new images (they never look at the field), and
    //  this version reads old images exactly as before. Like the whole header it is covered by SHA-256(header) in every AAD.
    //
    //  Then a sequence of records:  [type 1][index 8][length 4][payload][tag 16]
    //    0x10 META    UTF-8 "key=value" lines describing the source
    //    0x01 RAW     one chunk, stored as is
    //    0x02 DEFLATE one chunk, raw deflate
    //    0x03 ZERO    payload = count (8): run of chunks that are all zeros
    //    0x04 FREE    payload = count (8): run of chunks that hold no file system data
    //    0x7F END     payload = total chunks (8) + SHA-256 over every record header and tag
    //
    //  Encrypted images: payload is AES-256-GCM, nonce = [type,0,0,0,index], tag = GCM tag,
    //  AAD = SHA-256(header) + type + index + length. So every record is bound to the header,
    //  to its position and to its type. Unencrypted images use tag = SHA-256(AAD + payload)[0..16].
    // ------------------------------------------------------------------------------------------

    internal class ImageException : Exception
    {
        public ImageException(string message) : base(message) { }
    }

    internal sealed class ImageHeader
    {
        public const int Size = 128;
        public static readonly byte[] Magic = { (byte)'D', (byte)'D', (byte)'U', (byte)'P', (byte)'I', (byte)'M', (byte)'G', 0x1A };
        public const uint FlagEncrypted = 1, FlagCompressed = 2;

        public uint Flags;
        public int ChunkSize;
        public int SectorSize;
        public long DiskSize;
        public byte[] ImageId = new byte[16];
        public byte[] Salt = new byte[32];
        public int Iterations;
        public byte[] KeyCheck = new byte[16];      // all zeros = absent

        public bool HasKeyCheck
        {
            get { foreach (byte x in KeyCheck) if (x != 0) return true; return false; }
        }

        public bool Encrypted { get { return (Flags & FlagEncrypted) != 0; } }
        public bool Compressed { get { return (Flags & FlagCompressed) != 0; } }
        public long TotalChunks { get { return (DiskSize + ChunkSize - 1) / ChunkSize; } }

        public byte[] ToBytes()
        {
            byte[] b = new byte[Size];
            Buffer.BlockCopy(Magic, 0, b, 0, 8);
            b[8] = 1; b[10] = Size;
            Buffer.BlockCopy(BitConverter.GetBytes(Flags), 0, b, 12, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(ChunkSize), 0, b, 16, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(SectorSize), 0, b, 20, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(DiskSize), 0, b, 24, 8);
            Buffer.BlockCopy(ImageId, 0, b, 32, 16);
            Buffer.BlockCopy(Salt, 0, b, 48, 32);
            Buffer.BlockCopy(BitConverter.GetBytes(Iterations), 0, b, 80, 4);
            Buffer.BlockCopy(KeyCheck, 0, b, 84, 16);
            return b;
        }

        public static ImageHeader Parse(byte[] b)
        {
            for (int i = 0; i < 8; i++)
                if (b[i] != Magic[i]) throw new ImageException(L.T("err.notimage"));
            if (BitConverter.ToUInt16(b, 8) != 1 || BitConverter.ToUInt16(b, 10) != Size) throw new ImageException(L.T("err.version"));
            ImageHeader h = new ImageHeader();
            h.Flags = BitConverter.ToUInt32(b, 12);
            h.ChunkSize = BitConverter.ToInt32(b, 16);
            h.SectorSize = BitConverter.ToInt32(b, 20);
            h.DiskSize = BitConverter.ToInt64(b, 24);
            Buffer.BlockCopy(b, 32, h.ImageId, 0, 16);
            Buffer.BlockCopy(b, 48, h.Salt, 0, 32);
            h.Iterations = BitConverter.ToInt32(b, 80);
            Buffer.BlockCopy(b, 84, h.KeyCheck, 0, 16);
            if (h.ChunkSize < 65536 || h.ChunkSize > (16 << 20) || h.DiskSize <= 0 || h.Iterations < 1)
                throw new ImageException(L.T("err.corrupt"));
            // The count is not authenticated until the key exists; a huge one would hang the derivation.
            if (h.Iterations > Kdf.MaxIterations) throw new ImageException(L.F("err.kdfiter", h.Iterations));
            return h;
        }
    }

    internal static class Rec
    {
        public const byte Raw = 0x01, Deflate = 0x02, Zero = 0x03, Free = 0x04, Meta = 0x10, End = 0x7F;
        public const int HeadSize = 13;
    }

    /// <summary>Seals and opens records. Thread-safe.</summary>
    internal sealed class RecordCodec : IDisposable
    {
        readonly byte[] headerHash;
        readonly byte[] key;
        readonly ThreadLocal<AesGcm> gcm;

        public RecordCodec(byte[] header, byte[] key)
        {
            using (SHA256 sha = SHA256.Create()) headerHash = sha.ComputeHash(header);
            this.key = key;
            if (key != null) gcm = new ThreadLocal<AesGcm>(delegate { return new AesGcm(this.key); }, true);
        }

        byte[] Aad(byte type, long index, int len)
        {
            byte[] aad = new byte[45];
            Buffer.BlockCopy(headerHash, 0, aad, 0, 32);
            aad[32] = type;
            Buffer.BlockCopy(BitConverter.GetBytes(index), 0, aad, 33, 8);
            Buffer.BlockCopy(BitConverter.GetBytes(len), 0, aad, 41, 4);
            return aad;
        }

        static byte[] Nonce(byte type, long index)
        {
            byte[] n = new byte[12];
            n[0] = type;
            Buffer.BlockCopy(BitConverter.GetBytes(index), 0, n, 4, 8);
            return n;
        }

        static byte[] PlainTag(byte[] aad, byte[] data, int off, int len)
        {
            using (SHA256 sha = SHA256.Create())
            {
                sha.TransformBlock(aad, 0, aad.Length, null, 0);
                sha.TransformFinalBlock(data, off, len);
                byte[] t = new byte[16];
                Buffer.BlockCopy(sha.Hash, 0, t, 0, 16);
                return t;
            }
        }

        /// <summary>Returns a complete record: head + payload + tag.</summary>
        public byte[] Seal(byte type, long index, byte[] plain, int off, int len)
        {
            byte[] rec = new byte[Rec.HeadSize + len + 16];
            rec[0] = type;
            Buffer.BlockCopy(BitConverter.GetBytes(index), 0, rec, 1, 8);
            Buffer.BlockCopy(BitConverter.GetBytes(len), 0, rec, 9, 4);
            byte[] aad = Aad(type, index, len);
            if (key != null)
                gcm.Value.Encrypt(Nonce(type, index), aad, plain, off, len, rec, Rec.HeadSize, rec, Rec.HeadSize + len);
            else
            {
                Buffer.BlockCopy(plain, off, rec, Rec.HeadSize, len);
                Buffer.BlockCopy(PlainTag(aad, plain, off, len), 0, rec, Rec.HeadSize + len, 16);
            }
            return rec;
        }

        /// <summary>Verifies and decrypts the payload into <paramref name="output"/>. False when authentication fails.</summary>
        public bool Open(byte type, long index, byte[] stored, int len, byte[] tag, byte[] output)
        {
            byte[] aad = Aad(type, index, len);
            if (key != null) return gcm.Value.Decrypt(Nonce(type, index), aad, stored, 0, len, output, 0, tag);
            byte[] t = PlainTag(aad, stored, 0, len);
            int diff = 0;
            for (int i = 0; i < 16; i++) diff |= t[i] ^ tag[i];
            if (diff != 0) return false;
            Buffer.BlockCopy(stored, 0, output, 0, len);
            return true;
        }

        public void Dispose()
        {
            if (gcm != null)
            {
                foreach (AesGcm g in gcm.Values) g.Dispose();
                gcm.Dispose();
            }
            if (key != null) Array.Clear(key, 0, key.Length);
        }
    }

    internal sealed class ImageWriter : IDisposable
    {
        public readonly ImageHeader Header;
        readonly Stream s;
        readonly RecordCodec codec;
        readonly SHA256 chain = SHA256.Create();

        public ImageWriter(Stream output, long diskSize, int sectorSize, int chunkSize, bool compress, string password, string metadata)
        {
            s = output;
            Header = new ImageHeader();
            bool enc = !string.IsNullOrEmpty(password);
            Header.Flags = (enc ? ImageHeader.FlagEncrypted : 0) | (compress ? ImageHeader.FlagCompressed : 0);
            Header.ChunkSize = chunkSize;
            Header.SectorSize = sectorSize;
            Header.DiskSize = diskSize;
            Header.ImageId = Kdf.Random(16);
            Header.Salt = Kdf.Random(32);
            Header.Iterations = Kdf.Iterations;
            byte[] key = enc ? Kdf.Derive(password, Header.Salt, Header.Iterations) : null;
            // The key check goes into the header before it is hashed, so the AAD of every record covers it.
            if (enc) Header.KeyCheck = Kdf.KeyCheck(key);
#if VERIFYTEST
            // T13: DDUP_TEST_NO_KEYCHECK=1 writes an image as versions before 2.3.1 did, without the key check.
            if (Environment.GetEnvironmentVariable("DDUP_TEST_NO_KEYCHECK") == "1") Header.KeyCheck = new byte[16];
#endif
            byte[] hb = Header.ToBytes();
            codec = new RecordCodec(hb, key);
            s.Write(hb, 0, hb.Length);
            byte[] meta = Encoding.UTF8.GetBytes(metadata.Length == 0 ? "\n" : metadata);
            Write(codec.Seal(Rec.Meta, 0, meta, 0, meta.Length));
        }

        /// <summary>
        /// How many bytes one chunk takes in the image (its record included), without sealing it. Uses the very same deflate
        /// settings and the same "keep it raw unless it saves 1/16" rule as EncodeData; keep the two in step. For size estimates.
        /// </summary>
        public static int StoredSize(byte[] plain, int len, bool compress)
        {
            const int Overhead = 64;
            if (compress)
            {
                MemoryStream ms = new MemoryStream(len / 2 + 256);
                using (DeflateStream d = new DeflateStream(ms, CompressionLevel.Fastest, true)) d.Write(plain, 0, len);
                if (ms.Length < len - (len >> 4)) return (int)ms.Length + Overhead;
            }
            return len + Overhead;
        }

        /// <summary>Compresses and seals one chunk. Thread-safe.</summary>
        public byte[] EncodeData(long index, byte[] plain, int len)
        {
            if (Header.Compressed)
            {
                MemoryStream ms = new MemoryStream(len / 2 + 256);
                using (DeflateStream d = new DeflateStream(ms, CompressionLevel.Fastest, true)) d.Write(plain, 0, len);
                if (ms.Length < len - (len >> 4))
                    return codec.Seal(Rec.Deflate, index, ms.GetBuffer(), 0, (int)ms.Length);
            }
            return codec.Seal(Rec.Raw, index, plain, 0, len);
        }

        public byte[] EncodeRun(byte type, long index, long count)
        {
            return codec.Seal(type, index, BitConverter.GetBytes(count), 0, 8);
        }

        public void Write(byte[] rec)
        {
            chain.TransformBlock(rec, 0, Rec.HeadSize, null, 0);
            chain.TransformBlock(rec, rec.Length - 16, 16, null, 0);
            s.Write(rec, 0, rec.Length);
        }

        public void Finish(long totalChunks)
        {
            chain.TransformFinalBlock(new byte[0], 0, 0);
            byte[] p = new byte[40];
            Buffer.BlockCopy(BitConverter.GetBytes(totalChunks), 0, p, 0, 8);
            Buffer.BlockCopy(chain.Hash, 0, p, 8, 32);
            byte[] rec = codec.Seal(Rec.End, totalChunks, p, 0, 40);
            s.Write(rec, 0, rec.Length);
            s.Flush();
        }

        public void Dispose()
        {
            codec.Dispose();
            chain.Dispose();
        }
    }

    internal sealed class RawRecord
    {
        public byte Type;
        public long Index;
        public int Len;
        public byte[] Payload;
        public byte[] Tag;
    }

    internal sealed class ImageReader : IDisposable
    {
        public readonly ImageHeader Header;
        public string Metadata;
        readonly Stream s;
        readonly byte[] headerBytes;
        RecordCodec codec;
        readonly SHA256 chain = SHA256.Create();

        public ImageReader(Stream input)
        {
            s = input;
            headerBytes = new byte[ImageHeader.Size];
            if (!ReadExact(headerBytes, ImageHeader.Size)) throw new ImageException(L.T("err.notimage"));
            Header = ImageHeader.Parse(headerBytes);
        }

        /// <summary>Derives the key and reads the metadata record. Throws when the password is wrong.</summary>
        public void Unlock(string password)
        {
            Unlock(password, CancellationToken.None);
        }

        /// <summary>
        /// Same; the key derivation stops with OperationCanceledException when <paramref name="cancel"/> is set.
        /// With a key check in the header: a mismatch is a wrong password, a match with a failing first record is damage.
        /// Without one (images of versions before 2.3.1) a failing first record can only be reported as a wrong password.
        /// </summary>
        public void Unlock(string password, CancellationToken cancel)
        {
            if (Header.Encrypted && string.IsNullOrEmpty(password)) throw new ImageException(L.T("err.needpassword"));
            byte[] key = Header.Encrypted ? Kdf.Derive(password, Header.Salt, Header.Iterations, cancel) : null;
            bool keyChecked = false;
            if (key != null && Header.HasKeyCheck)
            {
                byte[] kc = Kdf.KeyCheck(key);
                int diff = 0;
                for (int i = 0; i < 16; i++) diff |= kc[i] ^ Header.KeyCheck[i];
                if (diff != 0)
                {
                    Array.Clear(key, 0, key.Length);
                    throw new ImageException(L.T("err.password"));
                }
                keyChecked = true;
            }
            codec = new RecordCodec(headerBytes, key);
            string damaged = keyChecked ? L.T("err.corruptstart") : L.T("err.corrupt");
            RawRecord r;
            try { r = Next(); }
            catch (ImageException ex)
            {
                // A garbled length or a cut file at the very start: after a matching key check, say where the damage is.
                if (keyChecked && ex.Message == L.T("err.corrupt")) throw new ImageException(damaged);
                throw;
            }
            if (r.Type != Rec.Meta) throw new ImageException(damaged);
            byte[] plain = new byte[r.Len];
            if (!codec.Open(r.Type, r.Index, r.Payload, r.Len, r.Tag, plain))
                throw new ImageException(Header.Encrypted && !keyChecked ? L.T("err.password") : damaged);
            Metadata = Encoding.UTF8.GetString(plain);
        }

        bool ReadExact(byte[] buf, int count)
        {
            int done = 0;
            while (done < count)
            {
                int n = s.Read(buf, done, count - done);
                if (n <= 0) return false;
                done += n;
            }
            return true;
        }

        public RawRecord Next()
        {
            byte[] head = new byte[Rec.HeadSize];
            if (!ReadExact(head, Rec.HeadSize)) throw new ImageException(L.T("err.truncated"));
            RawRecord r = new RawRecord();
            r.Type = head[0];
            r.Index = BitConverter.ToInt64(head, 1);
            r.Len = BitConverter.ToInt32(head, 9);
            int max = r.Type == Rec.Meta ? (4 << 20) : (r.Type == Rec.Raw || r.Type == Rec.Deflate) ? Header.ChunkSize : 64;
            if (r.Len <= 0 || r.Len > max) throw new ImageException(L.T("err.corrupt"));
            r.Payload = new byte[r.Len];
            r.Tag = new byte[16];
            if (!ReadExact(r.Payload, r.Len) || !ReadExact(r.Tag, 16)) throw new ImageException(L.T("err.truncated"));
            if (r.Type != Rec.End)
            {
                chain.TransformBlock(head, 0, Rec.HeadSize, null, 0);
                chain.TransformBlock(r.Tag, 0, 16, null, 0);
            }
            return r;
        }

        /// <summary>Verifies, decrypts and decompresses a data record into <paramref name="output"/>. Thread-safe.</summary>
        public void DecodeData(RawRecord r, byte[] output, int expectedLen)
        {
            if (r.Type == Rec.Raw)
            {
                if (r.Len != expectedLen || !codec.Open(r.Type, r.Index, r.Payload, r.Len, r.Tag, output))
                    throw new ImageException(L.F("err.chunk", r.Index));
                return;
            }
            byte[] comp = new byte[r.Len];
            if (!codec.Open(r.Type, r.Index, r.Payload, r.Len, r.Tag, comp)) throw new ImageException(L.F("err.chunk", r.Index));
            try
            {
                using (DeflateStream d = new DeflateStream(new MemoryStream(comp), CompressionMode.Decompress))
                {
                    int done = 0;
                    while (done < expectedLen)
                    {
                        int n = d.Read(output, done, expectedLen - done);
                        if (n <= 0) break;
                        done += n;
                    }
                    if (done != expectedLen || d.ReadByte() != -1) throw new ImageException(L.F("err.chunk", r.Index));
                }
            }
            catch (InvalidDataException) { throw new ImageException(L.F("err.chunk", r.Index)); }
        }

        public long DecodeRun(RawRecord r)
        {
            byte[] p = new byte[8];
            if (r.Len != 8 || !codec.Open(r.Type, r.Index, r.Payload, r.Len, r.Tag, p)) throw new ImageException(L.F("err.chunk", r.Index));
            return BitConverter.ToInt64(p, 0);
        }

        public void VerifyEnd(RawRecord r, long chunksSeen)
        {
            byte[] p = new byte[40];
            if (r.Len != 40 || !codec.Open(r.Type, r.Index, r.Payload, r.Len, r.Tag, p)) throw new ImageException(L.T("err.corrupt"));
            chain.TransformFinalBlock(new byte[0], 0, 0);
            byte[] h = chain.Hash;
            bool ok = BitConverter.ToInt64(p, 0) == chunksSeen && chunksSeen == Header.TotalChunks && r.Index == chunksSeen;
            for (int i = 0; i < 32; i++) ok &= h[i] == p[8 + i];
            if (!ok) throw new ImageException(L.T("err.corrupt"));
        }

        public void Dispose()
        {
            if (codec != null) codec.Dispose();
            chain.Dispose();
        }
    }
}
