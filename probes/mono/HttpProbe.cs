// T-U04 probe, question 7: Mono's System.Net.HttpListener serving a page on 127.0.0.1 with a random port and a one-time key.
//   mono HttpProbe.exe [seconds to serve, default 60] [port file]
// Prints the URL; serves "/?k=<key>" with an HTML page (animated, to judge rendering), "/api/ping?k=<key>" with JSON, 403 without the key.
// C# 5; build: csc /nologo /target:exe /out:HttpProbe.exe HttpProbe.cs
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

internal static class HttpProbe
{
    const string Page = @"<!DOCTYPE html><html><head><meta charset='utf-8'><title>Disk Duplicator</title><style>
body{margin:0;font:15px system-ui,sans-serif;background:#1f1e1d;color:#eee;display:flex;height:100vh}
nav{width:200px;background:#2a2927;padding:20px}nav div{padding:10px 12px;border-radius:8px;margin-bottom:6px}
nav .on{background:#d97757;color:#fff}main{flex:1;padding:28px}h1{font-weight:600;margin:0 0 16px}
.card{background:#2a2927;border-radius:12px;padding:16px;margin-bottom:12px;display:flex;justify-content:space-between}
.bar{height:8px;border-radius:4px;background:#3a3836;overflow:hidden;margin-top:20px}.bar i{display:block;height:100%;width:62%;background:#d97757;animation:p 2s ease-in-out infinite alternate}
@keyframes p{from{width:30%}to{width:80%}}small{color:#aaa}</style></head><body>
<nav><div class='on'>Backup</div><div>Restore</div><div>Clone</div><div>Verify</div><div>Partitions</div><div>Health</div></nav>
<main><h1>Backup</h1><div class='card'><span>Demo disk 1 &middot; 64 GB &middot; SATA</span><small>98%</small></div>
<div class='card'><span>Demo disk 2 &middot; 256 GB &middot; NVMe</span><small>100%</small></div>
<div class='bar'><i></i></div><p><small id='s'>served by Mono HttpListener</small></p></main>
<script>fetch('/api/ping'+location.search).then(r=>r.json()).then(j=>{document.getElementById('s').textContent='API: '+j.runtime+', '+j.time})</script>
</body></html>";

    static int FreePort()
    {
        TcpListener l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    static int Main(string[] args)
    {
        int seconds = args.Length > 0 ? int.Parse(args[0]) : 60;
        byte[] kb = new byte[16];
        using (System.Security.Cryptography.RandomNumberGenerator r = System.Security.Cryptography.RandomNumberGenerator.Create()) r.GetBytes(kb);
        string key = BitConverter.ToString(kb).Replace("-", "").ToLowerInvariant();
        int port = FreePort();
        HttpListener h = new HttpListener();
        h.Prefixes.Add("http://127.0.0.1:" + port + "/");
        h.Start();
        string url = "http://127.0.0.1:" + port + "/?k=" + key;
        Console.WriteLine("listening " + url);
        if (args.Length > 1) File.WriteAllText(args[1], url + "\n");
        DateTime end = DateTime.UtcNow.AddSeconds(seconds);
        IAsyncResult ar = null;
        while (DateTime.UtcNow < end)
        {
            if (ar == null) ar = h.BeginGetContext(null, null);
            if (!ar.AsyncWaitHandle.WaitOne(500)) continue;
            HttpListenerContext c = h.EndGetContext(ar);
            ar = null;
            string k = c.Request.QueryString["k"];
            string path = c.Request.Url.AbsolutePath;
            byte[] body;
            if (k != key) { c.Response.StatusCode = 403; body = Encoding.UTF8.GetBytes("forbidden"); }
            else if (path == "/api/ping")
            {
                c.Response.ContentType = "application/json";
                body = Encoding.UTF8.GetBytes("{\"runtime\":\"" + (Type.GetType("Mono.Runtime") != null ? "Mono" : ".NET") + "\",\"time\":\"" + DateTime.UtcNow.ToString("HH:mm:ss") + "\"}");
            }
            else { c.Response.ContentType = "text/html; charset=utf-8"; body = Encoding.UTF8.GetBytes(Page); }
            Console.WriteLine(c.Request.HttpMethod + " " + path + " from " + c.Request.RemoteEndPoint + " -> " + c.Response.StatusCode);
            c.Response.ContentLength64 = body.Length;
            c.Response.OutputStream.Write(body, 0, body.Length);
            c.Response.Close();
        }
        h.Stop();
        return 0;
    }
}
