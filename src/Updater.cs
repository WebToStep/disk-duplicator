using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace DiskDuplicator
{
    internal sealed class UpdateInfo
    {
        public Version Version;
        public string Url;
        public string Sha256;
        public long Size;
    }

    /// <summary>
    /// Self-update from GitHub Releases.
    ///
    /// The latest release is looked up over HTTPS. The new executable is accepted only if it comes from this
    /// project's release downloads, has the announced size and matches the SHA-256 published with the release.
    /// It then takes the place of the running file: Windows lets a running .exe be renamed, so the current one
    /// becomes "*.old", the new one gets its name, and the old file is deleted on the next start.
    /// </summary>
    internal static class Updater
    {
        const string Api = "https://api.github.com/repos/WebToStep/disk-duplicator/releases/latest";
        const string DownloadPrefix = "https://github.com/WebToStep/disk-duplicator/releases/download/";
        const string AssetName = "DiskDuplicator.exe";
        const long MaxSize = 64L << 20;

        static string ExePath { get { return Assembly.GetExecutingAssembly().Location; } }

        /// <summary>The check can be switched off: HKCU\Software\DiskDuplicator, CheckUpdates = 0.</summary>
        public static bool Enabled
        {
            get
            {
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\DiskDuplicator"))
                    {
                        object v = k != null ? k.GetValue("CheckUpdates") : null;
                        return v == null || Convert.ToInt32(v) != 0;
                    }
                }
                catch (Exception) { return true; }
            }
        }

        static HttpWebRequest Request(string url)
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;     // TLS 1.2
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "DiskDuplicator/" + Program.Version;
            req.Timeout = 15000;
            req.ReadWriteTimeout = 30000;
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            return req;
        }

        /// <summary>Returns the newer release, or null when this is the latest version. Throws when GitHub cannot be reached.</summary>
        public static UpdateInfo Check()
        {
            string json;
            HttpWebRequest req = Request(Api);
            req.Accept = "application/vnd.github+json";
            using (WebResponse resp = req.GetResponse())
            using (StreamReader sr = new StreamReader(resp.GetResponseStream()))
                json = sr.ReadToEnd();

            JavaScriptSerializer js = new JavaScriptSerializer();
            js.MaxJsonLength = 8 << 20;
            Dictionary<string, object> rel = js.Deserialize<Dictionary<string, object>>(json);
            string tag = Convert.ToString(Get(rel, "tag_name")).TrimStart('v', 'V');
            Version latest;
            if (!Version.TryParse(tag, out latest) || latest <= new Version(Program.Version)) return null;

            UpdateInfo u = new UpdateInfo();
            u.Version = latest;
            IEnumerable assets = Get(rel, "assets") as IEnumerable;
            if (assets != null)
                foreach (object o in assets)
                {
                    Dictionary<string, object> a = o as Dictionary<string, object>;
                    if (a == null || Convert.ToString(Get(a, "name")) != AssetName) continue;
                    u.Url = Convert.ToString(Get(a, "browser_download_url"));
                    u.Size = Convert.ToInt64(Get(a, "size") ?? 0);
                    string digest = Convert.ToString(Get(a, "digest"));
                    if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) u.Sha256 = digest.Substring(7);
                }
            if (string.IsNullOrEmpty(u.Sha256))
            {
                // Older releases: the checksum is written in the release notes.
                Match m = Regex.Match(Convert.ToString(Get(rel, "body")), @"SHA-256\W{1,4}([0-9a-fA-F]{64})");
                if (m.Success) u.Sha256 = m.Groups[1].Value;
            }
            if (u.Url == null || !u.Url.StartsWith(DownloadPrefix, StringComparison.Ordinal) ||
                string.IsNullOrEmpty(u.Sha256) || u.Sha256.Length != 64 || u.Size <= 0 || u.Size > MaxSize)
                throw new IOException(L.T("upd.err.release"));
            u.Sha256 = u.Sha256.ToLowerInvariant();
            return u;
        }

        static object Get(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) ? v : null;
        }

        /// <summary>Downloads the release, verifies it and puts it in place of the running executable.</summary>
        public static void Apply(UpdateInfo u, Action<long, long> progress)
        {
            string exe = ExePath, fresh = exe + ".new", old = exe + ".old";
            try
            {
                string hash;
                long total = 0;
                using (WebResponse resp = Request(u.Url).GetResponse())
                using (Stream net = resp.GetResponseStream())
                using (FileStream fs = new FileStream(fresh, FileMode.Create, FileAccess.Write, FileShare.None))
                using (SHA256 sha = SHA256.Create())
                {
                    byte[] buf = new byte[65536];
                    int n;
                    while ((n = net.Read(buf, 0, buf.Length)) > 0)
                    {
                        total += n;
                        if (total > u.Size) throw new IOException(L.T("upd.err.verify"));
                        sha.TransformBlock(buf, 0, n, null, 0);
                        fs.Write(buf, 0, n);
                        if (progress != null) progress(total, u.Size);
                    }
                    sha.TransformFinalBlock(buf, 0, 0);
                    hash = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
                    fs.Flush(true);
                }
                byte[] head = new byte[2];
                using (FileStream fs = File.OpenRead(fresh)) fs.Read(head, 0, 2);
                if (total != u.Size || hash != u.Sha256 || head[0] != 'M' || head[1] != 'Z')
                    throw new IOException(L.T("upd.err.verify"));

                if (File.Exists(old)) File.Delete(old);
                File.Move(exe, old);
                try { File.Move(fresh, exe); }
                catch { File.Move(old, exe); throw; }
            }
            catch
            {
                try { File.Delete(fresh); } catch (Exception) { }
                throw;
            }
        }

        /// <summary>Starts the freshly installed version. It inherits this process's administrator rights.</summary>
        public static void StartNew()
        {
            ProcessStartInfo psi = new ProcessStartInfo(ExePath);
            psi.UseShellExecute = false;
            Process.Start(psi);
        }

        /// <summary>Removes what a previous update left behind.</summary>
        public static void CleanupOld()
        {
            string exe = ExePath;
            ThreadPool.QueueUserWorkItem(delegate
            {
                foreach (string f in new string[] { exe + ".old", exe + ".new" })
                    for (int i = 0; i < 10 && File.Exists(f); i++)
                    {
                        try { File.Delete(f); }
                        catch (Exception) { Thread.Sleep(500); }
                    }
            });
        }
    }
}
