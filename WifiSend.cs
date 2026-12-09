// Wifi Send: right-click a file, scan the QR code with your phone, download it over Wi-Fi.
// Also lets the phone upload files back to the PC from the same page.
// Plain C# 5 so it compiles with the csc.exe that ships with Windows (.NET Framework 4.x).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WifiSend
{
    static class Program
    {
        public const string AppName = "Wifi Send";
        public static readonly string QueueDir = Path.Combine(Path.GetTempPath(), "WifiSend", "queue");
        public static readonly string ZipDir = Path.Combine(Path.GetTempPath(), "WifiSend", "zips");

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--install") return Installer.Install();
            if (args.Length > 0 && args[0] == "--uninstall") return Installer.Uninstall();
            if (args.Length > 0 && args[0] == "--firewall") return Installer.Firewall(true);
            if (args.Length > 0 && args[0] == "--remove-firewall") return Installer.Firewall(false);
            if (args.Length == 3 && args[0] == "--qrtest")
            {
                // Hidden test hook: write a QR PNG for the given text.
                using (Bitmap b = QrCode.Encode(args[1]).ToBitmap(8)) b.Save(args[2]);
                return 0;
            }

            bool receive = false;
            bool headless = false;
            string receiveDir = null;
            List<string> paths = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--receive") { receive = true; if (i + 1 < args.Length) { receiveDir = args[i + 1]; i++; } }
                else if (args[i] == "--headless") headless = true;
                else paths.Add(args[i]);
            }

            bool createdNew;
            Mutex mutex = new Mutex(true, "Local\\WifiSend_Primary", out createdNew);
            if (!createdNew)
            {
                // Another window is already open: hand our files to it and exit.
                Directory.CreateDirectory(QueueDir);
                foreach (string p in paths)
                {
                    string q = Path.Combine(QueueDir, Guid.NewGuid().ToString("N") + ".txt");
                    File.WriteAllText(q + ".tmp", Path.GetFullPath(p), Encoding.UTF8);
                    File.Move(q + ".tmp", q);
                }
                return 0;
            }

            try
            {
                Directory.CreateDirectory(QueueDir);
                foreach (string old in Directory.GetFiles(QueueDir))
                {
                    // Keep files queued in the last few seconds (multi-select race), drop stale ones.
                    if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(old)).TotalSeconds > 10) TryDelete(old);
                }

                string uploadDir = receiveDir;
                if (string.IsNullOrEmpty(uploadDir) || !Directory.Exists(uploadDir))
                    uploadDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

                Server server = new Server(uploadDir);
                foreach (string p in paths) server.AddPath(p);
                server.Start();

                if (headless)
                {
                    foreach (string ip in Net.CandidateAddresses()) Console.WriteLine(server.UrlFor(ip));
                    Console.WriteLine("Serving. Ctrl+C to stop.");
                    while (true) { Thread.Sleep(500); DrainQueue(server); }
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm(server, receive && paths.Count == 0));
                server.Stop();
            }
            finally
            {
                mutex.ReleaseMutex();
            }
            return 0;
        }

        public static void DrainQueue(Server server)
        {
            string[] files;
            try { files = Directory.GetFiles(QueueDir, "*.txt"); } catch { return; }
            Array.Sort(files);
            foreach (string f in files)
            {
                try
                {
                    string p = File.ReadAllText(f, Encoding.UTF8).Trim();
                    File.Delete(f);
                    // Zipping a folder can take a while, so keep it off the window's thread.
                    ThreadPool.QueueUserWorkItem(delegate { server.AddPath(p); });
                }
                catch { }
            }
        }

        public static void TryDelete(string f) { try { File.Delete(f); } catch { } }
    }

    // ------------------------------------------------------------------ network helpers
    static class Net
    {
        static bool IsVirtual(NetworkInterface ni)
        {
            string d = (ni.Description + " " + ni.Name).ToLowerInvariant();
            string[] bad = { "virtual", "vmware", "hyper-v", "vethernet", "virtualbox", "host-only", "loopback", "tap-", "tunnel", "wsl", "docker", "vpn", "bluetooth" };
            foreach (string b in bad) if (d.Contains(b)) return true;
            return false;
        }

        public static bool IsPrivate(IPAddress a)
        {
            if (IPAddress.IsLoopback(a)) return true;
            if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
            if (a.AddressFamily != AddressFamily.InterNetwork) return a.IsIPv6LinkLocal || a.IsIPv6SiteLocal;
            byte[] b = a.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        }

        // IPv4 addresses the phone could reach, best guess first (Wi-Fi with a gateway, then Ethernet, then the rest).
        public static List<string> CandidateAddresses()
        {
            List<KeyValuePair<int, string>> found = new List<KeyValuePair<int, string>>();
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                IPInterfaceProperties props;
                try { props = ni.GetIPProperties(); } catch { continue; }
                bool hasGateway = false;
                foreach (GatewayIPAddressInformation g in props.GatewayAddresses)
                    if (g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) hasGateway = true;
                foreach (UnicastIPAddressInformation u in props.UnicastAddresses)
                {
                    if (u.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(u.Address)) continue;
                    byte[] b = u.Address.GetAddressBytes();
                    if (b[0] == 169 && b[1] == 254) continue;
                    int score = 0;
                    if (hasGateway) score += 100;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) score += 50;
                    else if (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet) score += 30;
                    if (IsVirtual(ni)) score -= 200;
                    if (IsPrivate(u.Address)) score += 10;
                    found.Add(new KeyValuePair<int, string>(score, u.Address.ToString()));
                }
            }
            found.Sort(delegate(KeyValuePair<int, string> x, KeyValuePair<int, string> y) { return y.Key.CompareTo(x.Key); });
            List<string> result = new List<string>();
            foreach (KeyValuePair<int, string> kv in found) if (!result.Contains(kv.Value)) result.Add(kv.Value);
            if (result.Count == 0) result.Add("127.0.0.1");
            return result;
        }
    }

    // ------------------------------------------------------------------ HTTP server
    class SharedFile
    {
        public string Path;
        public string Name;
        public long Size;
    }

    class Server
    {
        public readonly string Token;
        public int Port;
        public readonly string UploadDir;
        public event Action<string> Log;
        public event Action FilesChanged;
        public DateTime LastActivity = DateTime.UtcNow;

        readonly List<SharedFile> files = new List<SharedFile>();
        TcpListener listener;
        volatile bool running;

        public Server(string uploadDir)
        {
            UploadDir = uploadDir;
            // 5-digit code so the link is easy to type. Guessing is stopped by BlockedAfter below.
            byte[] r = new byte[4];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(r);
            Token = (10000 + (int)(BitConverter.ToUInt32(r, 0) % 90000)).ToString(CultureInfo.InvariantCulture);
        }

        // Short form for typing: "192.168.1.20/12345" (no port when we got port 80).
        public string ShortUrlFor(string ip) { return ip + (Port == 80 ? "" : ":" + Port) + "/" + Token; }
        public string UrlFor(string ip) { return "http://" + ShortUrlFor(ip) + "/"; }

        // A device that asks for this many wrong codes is ignored for the rest of the session.
        const int BlockedAfter = 10;
        readonly Dictionary<string, int> wrongTries = new Dictionary<string, int>();

        public List<SharedFile> Files { get { lock (files) return new List<SharedFile>(files); } }

        void Say(string s) { Action<string> h = Log; if (h != null) h(s); }

        public void AddPath(string p)
        {
            try
            {
                p = System.IO.Path.GetFullPath(p);
                SharedFile f = null;
                if (Directory.Exists(p))
                {
                    string name = System.IO.Path.GetFileName(p.TrimEnd('\\', '/'));
                    if (string.IsNullOrEmpty(name)) name = "folder";
                    Say("Zipping folder " + name + "...");
                    Directory.CreateDirectory(Program.ZipDir);
                    string zip = System.IO.Path.Combine(Program.ZipDir, Guid.NewGuid().ToString("N").Substring(0, 8) + "_" + name + ".zip");
                    ZipFile.CreateFromDirectory(p, zip, CompressionLevel.Fastest, true);
                    f = new SharedFile { Path = zip, Name = name + ".zip", Size = new FileInfo(zip).Length };
                }
                else if (File.Exists(p))
                {
                    f = new SharedFile { Path = p, Name = System.IO.Path.GetFileName(p), Size = new FileInfo(p).Length };
                }
                if (f == null) return;
                lock (files)
                {
                    foreach (SharedFile e in files) if (string.Equals(e.Path, f.Path, StringComparison.OrdinalIgnoreCase)) return;
                    files.Add(f);
                }
                Action h = FilesChanged; if (h != null) h();
            }
            catch (Exception ex) { Say("Could not add " + p + ": " + ex.Message); }
        }

        public void Start()
        {
            // Port 80 first so the typed link needs no ":port"; it is often free on home PCs.
            List<int> ports = new List<int> { 80 };
            for (int p = 8765; p <= 8785; p++) ports.Add(p);
            foreach (int port in ports)
            {
                if (listener != null) break;
                try { TcpListener l = new TcpListener(IPAddress.Any, port); l.Start(); listener = l; Port = port; }
                catch (SocketException) { }
            }
            if (listener == null) { listener = new TcpListener(IPAddress.Any, 0); listener.Start(); Port = ((IPEndPoint)listener.LocalEndpoint).Port; }
            running = true;
            Thread t = new Thread(AcceptLoop); t.IsBackground = true; t.Start();
        }

        public void Stop()
        {
            running = false;
            try { listener.Stop(); } catch { }
            try { foreach (string z in Directory.GetFiles(Program.ZipDir)) Program.TryDelete(z); } catch { }
        }

        void AcceptLoop()
        {
            while (running)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); } catch { if (!running) return; continue; }
                Thread t = new Thread(delegate() { Handle(c); }); t.IsBackground = true; t.Start();
            }
        }

        // ---- request handling
        static string ReadLine(Stream s)
        {
            List<byte> buf = new List<byte>();
            while (true)
            {
                int b = s.ReadByte();
                if (b < 0) return buf.Count == 0 ? null : Encoding.UTF8.GetString(buf.ToArray());
                if (b == '\n') break;
                if (b != '\r') buf.Add((byte)b);
                if (buf.Count > 16384) throw new IOException("header too long");
            }
            return Encoding.UTF8.GetString(buf.ToArray());
        }

        void Handle(TcpClient client)
        {
            using (client)
            {
                try
                {
                    IPEndPoint remote = (IPEndPoint)client.Client.RemoteEndPoint;
                    if (!Net.IsPrivate(remote.Address)) return; // local network only
                    string who = remote.Address.ToString();
                    lock (wrongTries) { int n; if (wrongTries.TryGetValue(who, out n) && n >= BlockedAfter) return; }
                    client.ReceiveTimeout = 60000;
                    client.SendTimeout = 60000;
                    NetworkStream ns = client.GetStream();
                    BufferedStream s = new BufferedStream(ns, 65536);

                    string requestLine = ReadLine(s);
                    if (string.IsNullOrEmpty(requestLine)) return;
                    string[] parts = requestLine.Split(' ');
                    if (parts.Length < 2) return;
                    string method = parts[0].ToUpperInvariant();
                    string target = parts[1];
                    Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    string line;
                    while (!string.IsNullOrEmpty(line = ReadLine(s)))
                    {
                        int colon = line.IndexOf(':');
                        if (colon > 0) headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
                    }

                    string path = target, query = "";
                    int qm = target.IndexOf('?');
                    if (qm >= 0) { path = target.Substring(0, qm); query = target.Substring(qm + 1); }

                    string prefix = "/" + Token;
                    if (!path.StartsWith(prefix + "/", StringComparison.Ordinal) && path != prefix)
                    {
                        if (path != "/favicon.ico" && path != "/")
                        {
                            int n;
                            lock (wrongTries) { wrongTries.TryGetValue(who, out n); n++; wrongTries[who] = n; }
                            if (n == BlockedAfter) Say("Blocked " + who + " after " + n + " wrong codes");
                        }
                        Send(s, 404, "text/plain", "Wrong code. Check the number on the PC screen.");
                        return;
                    }
                    LastActivity = DateTime.UtcNow;
                    string rest = path.Length > prefix.Length ? path.Substring(prefix.Length + 1) : "";

                    if (path == prefix) { Redirect(s, prefix + "/"); return; }
                    if (method == "GET" && rest == "") { Send(s, 200, "text/html; charset=utf-8", Page.Html); return; }
                    if (method == "GET" && rest == "list") { Send(s, 200, "application/json; charset=utf-8", ListJson()); return; }
                    if (method == "GET" || method == "HEAD")
                    {
                        if (rest.StartsWith("f/", StringComparison.Ordinal))
                        {
                            string idx = rest.Substring(2);
                            int slash = idx.IndexOf('/');
                            if (slash >= 0) idx = idx.Substring(0, slash);
                            int i;
                            List<SharedFile> list = Files;
                            if (int.TryParse(idx, NumberStyles.None, CultureInfo.InvariantCulture, out i) && i >= 0 && i < list.Count)
                            {
                                SendFile(s, list[i], headers, method == "HEAD", remote.Address.ToString());
                                return;
                            }
                        }
                        Send(s, 404, "text/plain", "Not found");
                        return;
                    }
                    if (method == "POST" && rest == "up") { Upload(s, headers, query); return; }
                    Send(s, 405, "text/plain", "Method not allowed");
                }
                catch (Exception) { }
            }
        }

        string ListJson()
        {
            StringBuilder sb = new StringBuilder("{\"files\":[");
            List<SharedFile> list = Files;
            for (int i = 0; i < list.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"i\":").Append(i).Append(",\"name\":\"").Append(JsonEscape(list[i].Name)).Append("\",\"size\":").Append(list[i].Size).Append('}');
            }
            sb.Append("],\"uploadDir\":\"").Append(JsonEscape(System.IO.Path.GetFileName(UploadDir.TrimEnd('\\')))).Append("\"}");
            return sb.ToString();
        }

        static string JsonEscape(string s)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char c in s)
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.ToString();
        }

        static void WriteHead(Stream s, int code, string status, string type, long length, string extra)
        {
            StringBuilder h = new StringBuilder();
            h.Append("HTTP/1.1 ").Append(code).Append(' ').Append(status).Append("\r\n");
            if (type != null) h.Append("Content-Type: ").Append(type).Append("\r\n");
            if (length >= 0) h.Append("Content-Length: ").Append(length).Append("\r\n");
            h.Append("Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n");
            if (extra != null) h.Append(extra);
            h.Append("\r\n");
            byte[] b = Encoding.UTF8.GetBytes(h.ToString());
            s.Write(b, 0, b.Length);
        }

        static string StatusText(int code)
        {
            switch (code) { case 200: return "OK"; case 206: return "Partial Content"; case 302: return "Found"; case 404: return "Not Found"; case 405: return "Method Not Allowed"; case 416: return "Range Not Satisfiable"; case 400: return "Bad Request"; default: return "Error"; }
        }

        static void Send(Stream s, int code, string type, string body)
        {
            byte[] b = Encoding.UTF8.GetBytes(body);
            WriteHead(s, code, StatusText(code), type, b.Length, null);
            s.Write(b, 0, b.Length);
            s.Flush();
        }

        static void Redirect(Stream s, string to)
        {
            WriteHead(s, 302, "Found", null, 0, "Location: " + to + "\r\n");
            s.Flush();
        }

        static string ContentDisposition(string name)
        {
            StringBuilder ascii = new StringBuilder();
            foreach (char c in name) ascii.Append(c >= 0x20 && c < 0x7f && c != '"' && c != '\\' ? c : '_');
            return "attachment; filename=\"" + ascii + "\"; filename*=UTF-8''" + Uri.EscapeDataString(name);
        }

        void SendFile(Stream s, SharedFile f, Dictionary<string, string> headers, bool headOnly, string who)
        {
            FileInfo fi = new FileInfo(f.Path);
            if (!fi.Exists) { Send(s, 404, "text/plain", "File no longer exists"); return; }
            long total = fi.Length, start = 0, end = total - 1;
            bool partial = false;
            string range;
            if (headers.TryGetValue("Range", out range) && range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) && range.IndexOf(',') < 0)
            {
                string[] se = range.Substring(6).Split('-');
                long a, b;
                if (se[0].Length == 0 && long.TryParse(se[1], out b)) { start = Math.Max(0, total - b); partial = true; }
                else if (long.TryParse(se[0], out a))
                {
                    start = a; partial = true;
                    if (se.Length > 1 && long.TryParse(se[1], out b)) end = Math.Min(b, total - 1);
                }
                if (partial && (start >= total || start > end))
                {
                    WriteHead(s, 416, "Range Not Satisfiable", null, 0, "Content-Range: bytes */" + total + "\r\n");
                    s.Flush();
                    return;
                }
            }
            long len = total == 0 ? 0 : end - start + 1;
            string extra = "Content-Disposition: " + ContentDisposition(f.Name) + "\r\nAccept-Ranges: bytes\r\n";
            if (partial) extra += "Content-Range: bytes " + start + "-" + end + "/" + total + "\r\n";
            WriteHead(s, partial ? 206 : 200, partial ? "Partial Content" : "OK", "application/octet-stream", len, extra);
            if (headOnly) { s.Flush(); return; }
            if (!partial || start == 0) Say("Phone (" + who + ") is downloading " + f.Name + "...");
            using (FileStream fs = new FileStream(f.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                fs.Seek(start, SeekOrigin.Begin);
                byte[] buf = new byte[256 * 1024];
                long left = len;
                while (left > 0)
                {
                    int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, left));
                    if (n <= 0) break;
                    s.Write(buf, 0, n);
                    left -= n;
                    LastActivity = DateTime.UtcNow;
                }
                s.Flush();
                if (left == 0 && end == total - 1) Say("Sent " + f.Name + " (" + Pretty(total) + ")");
            }
        }

        static string SafeName(string n)
        {
            n = n.Replace('/', '_').Replace('\\', '_');
            foreach (char c in System.IO.Path.GetInvalidFileNameChars()) n = n.Replace(c, '_');
            n = n.Trim().TrimEnd('.');
            if (n.Length == 0) n = "upload";
            if (n.Length > 180) n = n.Substring(n.Length - 180);
            string stem = System.IO.Path.GetFileNameWithoutExtension(n).ToUpperInvariant();
            string[] reserved = { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "LPT1", "LPT2", "LPT3" };
            if (Array.IndexOf(reserved, stem) >= 0) n = "_" + n;
            return n;
        }

        void Upload(Stream s, Dictionary<string, string> headers, string query)
        {
            string name = null;
            foreach (string kv in query.Split('&'))
                if (kv.StartsWith("name=", StringComparison.Ordinal)) name = Uri.UnescapeDataString(kv.Substring(5).Replace('+', ' '));
            string cl;
            long length;
            if (name == null || !headers.TryGetValue("Content-Length", out cl) || !long.TryParse(cl, out length) || length < 0)
            { Send(s, 400, "text/plain", "Missing name or length"); return; }
            name = SafeName(name);
            Directory.CreateDirectory(UploadDir);
            string dest = System.IO.Path.Combine(UploadDir, name);
            string stemPart = System.IO.Path.GetFileNameWithoutExtension(name), ext = System.IO.Path.GetExtension(name);
            FileStream fs = null;
            for (int n = 1; fs == null && n < 1000; n++)
            {
                try { fs = new FileStream(dest, FileMode.CreateNew, FileAccess.Write); }
                catch (IOException) { if (!File.Exists(dest)) throw; dest = System.IO.Path.Combine(UploadDir, stemPart + " (" + n + ")" + ext); }
            }
            if (fs == null) { Send(s, 400, "text/plain", "Could not create file"); return; }
            string partialPath = dest;
            bool ok = false;
            Say("Receiving " + System.IO.Path.GetFileName(dest) + " (" + Pretty(length) + ")...");
            try
            {
                using (fs)
                {
                    byte[] buf = new byte[256 * 1024];
                    long left = length;
                    while (left > 0)
                    {
                        int n = s.Read(buf, 0, (int)Math.Min(buf.Length, left));
                        if (n <= 0) break;
                        fs.Write(buf, 0, n);
                        left -= n;
                        LastActivity = DateTime.UtcNow;
                    }
                    ok = left == 0;
                }
            }
            finally { if (!ok) Program.TryDelete(partialPath); }
            if (!ok) { Say("Upload of " + name + " was interrupted"); return; }
            Say("Saved " + dest);
            Send(s, 200, "application/json", "{\"saved\":\"" + JsonEscape(System.IO.Path.GetFileName(dest)) + "\"}");
        }

        public static string Pretty(long b)
        {
            string[] u = { "B", "KB", "MB", "GB", "TB" };
            double d = b; int i = 0;
            while (d >= 1024 && i < u.Length - 1) { d /= 1024; i++; }
            return (i == 0 ? d.ToString("0") : d.ToString("0.0", CultureInfo.InvariantCulture)) + " " + u[i];
        }
    }

    // ------------------------------------------------------------------ phone web page
    static class Page
    {
        public const string Html = @"<!doctype html>
<html lang=""en""><head><meta charset=""utf-8"">
<meta name=""viewport"" content=""width=device-width,initial-scale=1"">
<title>Wifi Send</title>
<style>
:root{color-scheme:light dark;--bg:#f5f5f2;--card:#fff;--ink:#1d1d1b;--mute:#6b6b66;--acc:#0b6e4f;--line:#e2e2dc}
@media(prefers-color-scheme:dark){:root{--bg:#141413;--card:#1f1f1d;--ink:#f0f0ea;--mute:#a3a39c;--acc:#3fbf8f;--line:#33332f}}
*{box-sizing:border-box}body{margin:0;font:16px/1.4 system-ui,-apple-system,Segoe UI,Roboto,sans-serif;background:var(--bg);color:var(--ink)}
main{max-width:560px;margin:0 auto;padding:20px 16px 40px}h1{font-size:22px;margin:4px 0 2px}p.sub{margin:0 0 18px;color:var(--mute)}
h2{font-size:14px;text-transform:uppercase;letter-spacing:.06em;color:var(--mute);margin:26px 0 8px}
.card{background:var(--card);border:1px solid var(--line);border-radius:14px;overflow:hidden}
.row{display:flex;align-items:center;gap:12px;padding:14px 14px;border-top:1px solid var(--line)}.row:first-child{border-top:0}
.name{flex:1;min-width:0;word-break:break-word}.size{color:var(--mute);font-size:13px}
a.btn,label.btn,button.btn{display:inline-block;background:var(--acc);color:#fff;text-decoration:none;border:0;border-radius:10px;padding:10px 16px;font:600 15px system-ui,sans-serif;cursor:pointer;white-space:nowrap}
label.btn{display:block;text-align:center;padding:16px}
.empty{padding:16px;color:var(--mute)}input[type=file]{display:none}
.prog{height:6px;background:var(--line);border-radius:3px;overflow:hidden;margin-top:6px}.prog i{display:block;height:100%;width:0;background:var(--acc)}
.ok{color:var(--acc);font-weight:600}.err{color:#c0392b;font-weight:600}
</style></head><body><main>
<h1>Wifi Send</h1><p class=""sub"">Files shared from your PC over this Wi-Fi network.</p>
<h2>From PC to phone</h2><div class=""card"" id=""files""><div class=""empty"">Loading...</div></div>
<h2>From phone to PC</h2>
<label class=""btn"" for=""pick"">Choose files to send to the PC</label><input type=""file"" id=""pick"" multiple>
<p class=""sub"" style=""margin-top:8px"" id=""dest""></p>
<div class=""card"" id=""ups"" style=""display:none""></div>
</main><script>
function fmt(b){var u=['B','KB','MB','GB','TB'],i=0;while(b>=1024&&i<4){b/=1024;i++}return (i?b.toFixed(1):b)+' '+u[i]}
function esc(s){var d=document.createElement('div');d.textContent=s;return d.innerHTML}
var last='';
function load(){fetch('list',{cache:'no-store'}).then(function(r){return r.json()}).then(function(j){
 var key=JSON.stringify(j);if(key===last)return;last=key;
 document.getElementById('dest').textContent='They will be saved in the PC\'s '+j.uploadDir+' folder.';
 var h='';j.files.forEach(function(f){h+='<div class=""row""><div class=""name"">'+esc(f.name)+'<div class=""size"">'+fmt(f.size)+'</div></div><a class=""btn"" href=""f/'+f.i+'/'+encodeURIComponent(f.name)+'"" download>Download</a></div>'});
 document.getElementById('files').innerHTML=h||'<div class=""empty"">Nothing shared yet. Right-click a file on the PC and choose Wifi send.</div>';
}).catch(function(){})}
load();setInterval(load,3000);
var queue=[],busy=false;
document.getElementById('pick').addEventListener('change',function(e){var box=document.getElementById('ups');box.style.display='block';
 Array.prototype.forEach.call(e.target.files,function(f){var row=document.createElement('div');row.className='row';
  row.innerHTML='<div class=""name"">'+esc(f.name)+'<div class=""size"">'+fmt(f.size)+'</div><div class=""prog""><i></i></div></div><span class=""st"">Waiting</span>';
  box.appendChild(row);queue.push({f:f,row:row})});e.target.value='';next()});
function next(){if(busy||!queue.length)return;busy=true;var it=queue.shift(),bar=it.row.querySelector('i'),st=it.row.querySelector('.st');
 var x=new XMLHttpRequest();x.open('POST','up?name='+encodeURIComponent(it.f.name));
 x.upload.onprogress=function(e){if(e.lengthComputable){var p=Math.round(e.loaded*100/e.total);bar.style.width=p+'%';st.textContent=p+'%'}};
 x.onload=function(){if(x.status==200){bar.style.width='100%';st.textContent='Sent';st.className='st ok'}else{st.textContent='Failed';st.className='st err'}busy=false;next()};
 x.onerror=function(){st.textContent='Failed';st.className='st err';busy=false;next()};
 st.textContent='0%';x.send(it.f)}
</script></body></html>";
    }

    // ------------------------------------------------------------------ desktop window
    class MainForm : Form
    {
        readonly Server server;
        readonly PictureBox qr = new PictureBox();
        readonly ComboBox ipBox = new ComboBox();
        readonly TextBox urlBox = new TextBox();
        readonly Label filesLabel = new Label();
        readonly ListBox log = new ListBox();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(15);

        public MainForm(Server server, bool receiveOnly)
        {
            this.server = server;
            Text = receiveOnly ? "Wifi Send - receive from phone" : "Wifi Send";
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            Font = new Font("Segoe UI", 9.5f);
            BackColor = Color.White;
            ClientSize = new Size(380, 600);

            Label title = new Label { Text = receiveOnly ? "Scan to send files to this PC" : "Scan with your phone's camera", Font = new Font("Segoe UI Semibold", 13f), AutoSize = false, TextAlign = ContentAlignment.MiddleCenter, Bounds = new Rectangle(10, 10, 360, 30) };
            qr.Bounds = new Rectangle(40, 45, 300, 300);
            qr.SizeMode = PictureBoxSizeMode.Zoom;
            filesLabel.Bounds = new Rectangle(15, 350, 350, 40);
            filesLabel.TextAlign = ContentAlignment.MiddleCenter;
            Label netLabel = new Label { Text = "Network address:", Bounds = new Rectangle(15, 397, 110, 22), TextAlign = ContentAlignment.MiddleLeft };
            ipBox.Bounds = new Rectangle(125, 395, 240, 24);
            ipBox.DropDownStyle = ComboBoxStyle.DropDownList;
            foreach (string ip in Net.CandidateAddresses()) ipBox.Items.Add(ip);
            ipBox.SelectedIndexChanged += delegate { RefreshQr(); };
            urlBox.Bounds = new Rectangle(15, 424, 280, 26);
            urlBox.ReadOnly = true;
            urlBox.Font = new Font("Segoe UI Semibold", 11f);
            urlBox.TextAlign = HorizontalAlignment.Center;
            Button copy = new Button { Text = "Copy link", Bounds = new Rectangle(300, 424, 65, 26) };
            copy.Click += delegate { try { Clipboard.SetText(server.UrlFor((string)ipBox.SelectedItem)); } catch { } };
            log.Bounds = new Rectangle(15, 458, 350, 95);
            log.IntegralHeight = false;
            log.HorizontalScrollbar = true;
            Button stop = new Button { Text = "Stop sharing", Bounds = new Rectangle(15, 560, 350, 30) };
            stop.Click += delegate { Close(); };
            Controls.AddRange(new Control[] { title, qr, filesLabel, netLabel, ipBox, urlBox, copy, log, stop });

            server.Log += delegate(string s) { Ui(delegate { AddLog(s); }); };
            server.FilesChanged += delegate { Ui(UpdateFiles); };
            ipBox.SelectedIndex = 0;
            UpdateFiles();
            AddLog("Phone must be on the same Wi-Fi. Closes after 15 minutes idle.");

            timer.Interval = 500;
            timer.Tick += delegate
            {
                Program.DrainQueue(server);
                if (DateTime.UtcNow - server.LastActivity > IdleLimit) Close();
            };
            timer.Start();
        }

        void Ui(MethodInvoker a) { try { if (IsHandleCreated) BeginInvoke(a); else a(); } catch { } }

        void AddLog(string s)
        {
            log.Items.Add(DateTime.Now.ToString("HH:mm") + "  " + s);
            log.TopIndex = Math.Max(0, log.Items.Count - 1);
        }

        void UpdateFiles()
        {
            List<SharedFile> f = server.Files;
            if (f.Count == 0) filesLabel.Text = "Phone can upload files to " + server.UploadDir;
            else if (f.Count == 1) filesLabel.Text = f[0].Name + "  (" + Server.Pretty(f[0].Size) + ")";
            else
            {
                long t = 0; foreach (SharedFile x in f) t += x.Size;
                filesLabel.Text = f.Count + " files  (" + Server.Pretty(t) + ")";
            }
        }

        void RefreshQr()
        {
            string url = server.UrlFor((string)ipBox.SelectedItem);
            urlBox.Text = server.ShortUrlFor((string)ipBox.SelectedItem);
            Image old = qr.Image;
            qr.Image = QrCode.Encode(url).ToBitmap(10);
            if (old != null) old.Dispose();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Activate();
        }
    }

    // ------------------------------------------------------------------ registry install
    static class Installer
    {
        const string Root = @"Software\Classes\";

        static void Verb(string key, string label, string command, string icon)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(Root + key))
            {
                k.SetValue("", label);
                k.SetValue("Icon", icon);
                k.SetValue("MultiSelectModel", "Player");
                using (RegistryKey c = k.CreateSubKey("command")) c.SetValue("", command);
            }
        }

        public static int Install()
        {
            string exe = Application.ExecutablePath;
            string q = "\"" + exe + "\"";
            Verb(@"*\shell\WifiSend", "Wifi send", q + " \"%1\"", exe);
            Verb(@"Directory\shell\WifiSend", "Wifi send", q + " \"%1\"", exe);
            Verb(@"Directory\Background\shell\WifiReceive", "Wifi receive from phone", q + " --receive \"%V\"", exe);
            Verb(@"DesktopBackground\shell\WifiReceive", "Wifi receive from phone", q + " --receive \"%V\"", exe);
            return 0;
        }

        static void Netsh(string args)
        {
            System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo("netsh", args);
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            using (System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi)) p.WaitForExit();
        }

        // Needs admin: lets devices on the local network (only) reach this program.
        public static int Firewall(bool add)
        {
            try
            {
                Netsh("advfirewall firewall delete rule name=\"Wifi Send\"");
                if (add)
                    Netsh("advfirewall firewall add rule name=\"Wifi Send\" dir=in action=allow protocol=TCP profile=any remoteip=localsubnet enable=yes program=\"" + Application.ExecutablePath + "\"");
                return 0;
            }
            catch { return 1; }
        }

        public static int Uninstall()
        {
            string[] keys = { @"*\shell\WifiSend", @"Directory\shell\WifiSend", @"Directory\Background\shell\WifiReceive", @"DesktopBackground\shell\WifiReceive" };
            foreach (string k in keys) { try { Registry.CurrentUser.DeleteSubKeyTree(Root + k, false); } catch { } }
            return 0;
        }
    }

    // ------------------------------------------------------------------ QR code encoder (byte mode, ECC level M)
    class QrCode
    {
        static readonly int[] EccPerBlock = { -1, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26, 30, 22, 22, 24, 24, 28, 28, 26, 26, 26, 26, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28 };
        static readonly int[] NumBlocks = { -1, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5, 5, 8, 9, 9, 10, 10, 11, 13, 14, 16, 17, 17, 18, 20, 21, 23, 25, 26, 28, 29, 31, 33, 35, 37, 38, 40, 43, 45, 47, 49 };
        const int FormatBitsM = 0;

        public readonly int Size;
        readonly bool[,] modules;
        readonly bool[,] isFunction;

        public static QrCode Encode(string text)
        {
            byte[] data = Encoding.UTF8.GetBytes(text);
            for (int ver = 1; ver <= 40; ver++)
            {
                int capBits = DataCodewords(ver) * 8;
                int ccBits = ver <= 9 ? 8 : 16;
                if (4 + ccBits + data.Length * 8 <= capBits) return new QrCode(ver, data);
            }
            throw new ArgumentException("Text too long for a QR code");
        }

        static int RawDataModules(int ver)
        {
            int result = (16 * ver + 128) * ver + 64;
            if (ver >= 2)
            {
                int numAlign = ver / 7 + 2;
                result -= (25 * numAlign - 10) * numAlign - 55;
                if (ver >= 7) result -= 36;
            }
            return result;
        }

        static int DataCodewords(int ver) { return RawDataModules(ver) / 8 - EccPerBlock[ver] * NumBlocks[ver]; }

        QrCode(int ver, byte[] data)
        {
            Size = ver * 4 + 17;
            modules = new bool[Size, Size];
            isFunction = new bool[Size, Size];

            // Data bits
            List<bool> bits = new List<bool>();
            Action<int, int> append = delegate(int val, int len) { for (int i = len - 1; i >= 0; i--) bits.Add(((val >> i) & 1) != 0); };
            append(4, 4);
            append(data.Length, ver <= 9 ? 8 : 16);
            foreach (byte b in data) append(b, 8);
            int cap = DataCodewords(ver) * 8;
            append(0, Math.Min(4, cap - bits.Count));
            append(0, (8 - bits.Count % 8) % 8);
            for (int pad = 0xEC; bits.Count < cap; pad ^= 0xEC ^ 0x11) append(pad, 8);
            byte[] dataCw = new byte[bits.Count / 8];
            for (int i = 0; i < bits.Count; i++) if (bits[i]) dataCw[i >> 3] |= (byte)(1 << (7 - (i & 7)));

            DrawFunctionPatterns(ver);
            byte[] all = AddEccAndInterleave(ver, dataCw);
            DrawCodewords(all);

            int best = 0; long minPenalty = long.MaxValue;
            for (int m = 0; m < 8; m++)
            {
                ApplyMask(m); DrawFormatBits(m);
                long p = Penalty();
                if (p < minPenalty) { best = m; minPenalty = p; }
                ApplyMask(m);
            }
            ApplyMask(best); DrawFormatBits(best);
        }

        void Set(int x, int y, bool dark) { modules[y, x] = dark; isFunction[y, x] = true; }

        void DrawFunctionPatterns(int ver)
        {
            for (int i = 0; i < Size; i++) { Set(6, i, i % 2 == 0); Set(i, 6, i % 2 == 0); }
            DrawFinder(3, 3); DrawFinder(Size - 4, 3); DrawFinder(3, Size - 4);
            int[] pos = AlignmentPositions(ver);
            int n = pos.Length;
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                    if (!((i == 0 && j == 0) || (i == 0 && j == n - 1) || (i == n - 1 && j == 0)))
                        for (int dy = -2; dy <= 2; dy++)
                            for (int dx = -2; dx <= 2; dx++)
                                Set(pos[i] + dx, pos[j] + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
            DrawFormatBits(0);
            if (ver >= 7)
            {
                int rem = ver;
                for (int i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
                int vbits = ver << 12 | rem;
                for (int i = 0; i < 18; i++)
                {
                    bool bit = ((vbits >> i) & 1) != 0;
                    int a = Size - 11 + i % 3, b = i / 3;
                    Set(a, b, bit); Set(b, a, bit);
                }
            }
        }

        void DrawFinder(int x, int y)
        {
            for (int dy = -4; dy <= 4; dy++)
                for (int dx = -4; dx <= 4; dx++)
                {
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    int xx = x + dx, yy = y + dy;
                    if (xx >= 0 && xx < Size && yy >= 0 && yy < Size) Set(xx, yy, dist != 2 && dist != 4);
                }
        }

        int[] AlignmentPositions(int ver)
        {
            if (ver == 1) return new int[0];
            int numAlign = ver / 7 + 2;
            int step = ver == 32 ? 26 : (ver * 4 + numAlign * 2 + 1) / (numAlign * 2 - 2) * 2;
            int[] result = new int[numAlign];
            result[0] = 6;
            for (int i = numAlign - 1, p = Size - 7; i >= 1; i--, p -= step) result[i] = p;
            return result;
        }

        void DrawFormatBits(int mask)
        {
            int data = FormatBitsM << 3 | mask;
            int rem = data;
            for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
            int bits = (data << 10 | rem) ^ 0x5412;
            for (int i = 0; i <= 5; i++) Set(8, i, Bit(bits, i));
            Set(8, 7, Bit(bits, 6)); Set(8, 8, Bit(bits, 7)); Set(7, 8, Bit(bits, 8));
            for (int i = 9; i < 15; i++) Set(14 - i, 8, Bit(bits, i));
            for (int i = 0; i < 8; i++) Set(Size - 1 - i, 8, Bit(bits, i));
            for (int i = 8; i < 15; i++) Set(8, Size - 15 + i, Bit(bits, i));
            Set(8, Size - 8, true);
        }

        static bool Bit(int x, int i) { return ((x >> i) & 1) != 0; }

        static byte[] AddEccAndInterleave(int ver, byte[] data)
        {
            int numBlocks = NumBlocks[ver], eccLen = EccPerBlock[ver];
            int raw = RawDataModules(ver) / 8;
            int numShort = numBlocks - raw % numBlocks;
            int shortLen = raw / numBlocks;
            byte[] div = RsDivisor(eccLen);
            List<byte[]> blocks = new List<byte[]>();
            for (int i = 0, k = 0; i < numBlocks; i++)
            {
                int datLen = shortLen - eccLen + (i < numShort ? 0 : 1);
                byte[] dat = new byte[datLen];
                Array.Copy(data, k, dat, 0, datLen);
                k += datLen;
                byte[] ecc = RsRemainder(dat, div);
                byte[] block = new byte[shortLen + 1];
                Array.Copy(dat, 0, block, 0, datLen);
                Array.Copy(ecc, 0, block, shortLen + 1 - eccLen, eccLen);
                blocks.Add(block);
            }
            List<byte> result = new List<byte>();
            for (int i = 0; i < blocks[0].Length; i++)
                for (int j = 0; j < blocks.Count; j++)
                    if (i != shortLen - eccLen || j >= numShort) result.Add(blocks[j][i]);
            return result.ToArray();
        }

        static byte[] RsDivisor(int degree)
        {
            byte[] r = new byte[degree];
            r[degree - 1] = 1;
            int root = 1;
            for (int i = 0; i < degree; i++)
            {
                for (int j = 0; j < r.Length; j++)
                {
                    r[j] = (byte)RsMul(r[j], root);
                    if (j + 1 < r.Length) r[j] ^= r[j + 1];
                }
                root = RsMul(root, 2);
            }
            return r;
        }

        static byte[] RsRemainder(byte[] data, byte[] div)
        {
            byte[] r = new byte[div.Length];
            foreach (byte b in data)
            {
                int factor = b ^ r[0];
                Array.Copy(r, 1, r, 0, r.Length - 1);
                r[r.Length - 1] = 0;
                for (int i = 0; i < r.Length; i++) r[i] ^= (byte)RsMul(div[i], factor);
            }
            return r;
        }

        static int RsMul(int x, int y)
        {
            int z = 0;
            for (int i = 7; i >= 0; i--)
            {
                z = (z << 1) ^ ((z >> 7) * 0x11D);
                z ^= ((y >> i) & 1) * x;
            }
            return z & 0xFF;
        }

        void DrawCodewords(byte[] data)
        {
            int i = 0;
            for (int right = Size - 1; right >= 1; right -= 2)
            {
                if (right == 6) right = 5;
                for (int vert = 0; vert < Size; vert++)
                    for (int j = 0; j < 2; j++)
                    {
                        int x = right - j;
                        bool upward = ((right + 1) & 2) == 0;
                        int y = upward ? Size - 1 - vert : vert;
                        if (!isFunction[y, x] && i < data.Length * 8)
                        {
                            modules[y, x] = Bit(data[i >> 3], 7 - (i & 7));
                            i++;
                        }
                    }
            }
        }

        void ApplyMask(int m)
        {
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
                    bool inv;
                    switch (m)
                    {
                        case 0: inv = (x + y) % 2 == 0; break;
                        case 1: inv = y % 2 == 0; break;
                        case 2: inv = x % 3 == 0; break;
                        case 3: inv = (x + y) % 3 == 0; break;
                        case 4: inv = (x / 3 + y / 2) % 2 == 0; break;
                        case 5: inv = x * y % 2 + x * y % 3 == 0; break;
                        case 6: inv = (x * y % 2 + x * y % 3) % 2 == 0; break;
                        default: inv = ((x + y) % 2 + x * y % 3) % 2 == 0; break;
                    }
                    if (inv && !isFunction[y, x]) modules[y, x] = !modules[y, x];
                }
        }

        // Simplified penalty (runs, 2x2 blocks, finder-like patterns, balance); any mask gives a valid code.
        long Penalty()
        {
            long p = 0;
            for (int pass = 0; pass < 2; pass++)
                for (int a = 0; a < Size; a++)
                {
                    int run = 0; bool prev = false;
                    for (int b = 0; b < Size; b++)
                    {
                        bool c = pass == 0 ? modules[a, b] : modules[b, a];
                        if (b > 0 && c == prev) { run++; if (run == 5) p += 3; else if (run > 5) p++; }
                        else run = 1;
                        prev = c;
                        if (b >= 6)
                        {
                            bool[] w = new bool[7];
                            for (int k = 0; k < 7; k++) w[k] = pass == 0 ? modules[a, b - 6 + k] : modules[b - 6 + k, a];
                            if (w[0] && !w[1] && w[2] && w[3] && w[4] && !w[5] && w[6]) p += 40;
                        }
                    }
                }
            int dark = 0;
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
                    if (modules[y, x]) dark++;
                    if (x < Size - 1 && y < Size - 1)
                    {
                        bool c = modules[y, x];
                        if (c == modules[y, x + 1] && c == modules[y + 1, x] && c == modules[y + 1, x + 1]) p += 3;
                    }
                }
            int total = Size * Size;
            int k2 = (Math.Abs(dark * 20 - total * 10) + total - 1) / total - 1;
            p += Math.Max(0, k2) * 10;
            return p;
        }

        public Bitmap ToBitmap(int scale)
        {
            const int border = 4;
            int dim = (Size + border * 2) * scale;
            Bitmap bmp = new Bitmap(dim, dim);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.White);
                for (int y = 0; y < Size; y++)
                    for (int x = 0; x < Size; x++)
                        if (modules[y, x]) g.FillRectangle(Brushes.Black, (x + border) * scale, (y + border) * scale, scale, scale);
            }
            return bmp;
        }
    }
}
