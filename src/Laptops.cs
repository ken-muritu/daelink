using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace Daelink
{
    [DataContract]
    sealed class Laptop
    {
        [DataMember(Name = "name")] public string Name;
        [DataMember(Name = "user")] public string User;
        [DataMember(Name = "host")] public string Host;
        [DataMember(Name = "sound", EmitDefaultValue = false)] public string Sound;   // Desktop sound: auto (or null), here, there
        [DataMember(Name = "mic", EmitDefaultValue = false)] public bool Mic;
    }

    sealed class Peer
    {
        public string Name, Ip, Os;
        public bool Online;
    }

    sealed class TailscaleState
    {
        public bool Installed, SignedIn;
        public string Ip;
        public List<Peer> Peers = new List<Peer>();
    }

    /// <summary>
    /// Other laptops: pair a Windows laptop once, then open its terminal or full desktop from here. Same job and same
    /// rules as linux/daelink/laptops.py: everything goes over Tailscale (a private link, nothing exposed to the
    /// internet) with key-only SSH and Remote Desktop.
    /// </summary>
    static class Laptops
    {
        static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Daelink");
        static readonly string FilePath = Path.Combine(Dir, "laptops.json");
        static readonly string KeyPath = Path.Combine(Dir, "laptop_key");
        static readonly int[] RdpPorts = { 3389, 3390 };
        static readonly Regex HostRe = new Regex(@"^[A-Za-z0-9][A-Za-z0-9.\-]{0,252}$");
        static readonly Regex UserRe = new Regex(@"^[^\s""'`;&|<>$\\/:*?]{1,64}$");
        static readonly Regex PubKeyRe = new Regex(@"^ssh-ed25519 [A-Za-z0-9+/=]+( [\w.@\-]+)?$");

        // ---- Tailscale ----

        static string TailscaleExe()
        {
            foreach (var root in new[] { Environment.GetEnvironmentVariable("ProgramFiles"), Environment.GetEnvironmentVariable("ProgramFiles(x86)") })
            {
                if (string.IsNullOrEmpty(root)) continue;
                var p = Path.Combine(root, "Tailscale", "tailscale.exe");
                if (File.Exists(p)) return p;
            }
            return FindOnPath("tailscale.exe");
        }

        static string FindOnPath(string exe)
        {
            foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                try { var p = Path.Combine(d.Trim(), exe); if (File.Exists(p)) return p; } catch (ArgumentException) { }
            }
            return null;
        }

        static string Run(string exe, string args, int timeoutMs, out int exitCode) => Run(exe, args, timeoutMs, out exitCode, out _);

        /// <summary>The output, or null when it did not finish in time or could not start.</summary>
        static string Run(string exe, string args, int timeoutMs, out int exitCode, out string errors)
        {
            exitCode = -1;
            errors = "";
            try
            {
                var psi = new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                };
                using (var p = Process.Start(psi))
                {
                    var err = p.StandardError.ReadToEndAsync();
                    var output = p.StandardOutput.ReadToEndAsync();
                    if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch (InvalidOperationException) { } return null; }
                    if (err.Wait(1000)) errors = err.Result;
                    exitCode = p.ExitCode;
                    return output.Wait(1000) ? output.Result : null;
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException) { return null; }
        }

        /// <summary>What Daelink needs from `tailscale status --json`: our own address and the other devices.</summary>
        public static TailscaleState ParseTailscale(string json)
        {
            var state = new TailscaleState();
            try
            {
                var data = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(json) as Dictionary<string, object>;
                if (data == null) return state;
                var self = data.ContainsKey("Self") ? data["Self"] as Dictionary<string, object> : null;
                var ips = V4(self);
                state.Ip = ips.FirstOrDefault();
                state.SignedIn = (data.ContainsKey("BackendState") ? data["BackendState"] as string : null) == "Running" && state.Ip != null;
                var peers = data.ContainsKey("Peer") ? data["Peer"] as Dictionary<string, object> : null;
                if (peers != null)
                {
                    foreach (var o in peers.Values)
                    {
                        var p = o as Dictionary<string, object>;
                        var v4 = V4(p);
                        if (p == null || v4.Count == 0) continue;
                        string name = Str(p, "HostName");
                        if (name == "") name = Str(p, "DNSName");
                        if (name == "") name = v4[0];
                        state.Peers.Add(new Peer
                        {
                            Name = name.Split('.')[0], Ip = v4[0], Os = Str(p, "OS").ToLowerInvariant(),
                            Online = p.ContainsKey("Online") && p["Online"] is bool b && b,
                        });
                    }
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException) { return new TailscaleState(); }
            return state;
        }

        static string Str(Dictionary<string, object> d, string key) => d != null && d.ContainsKey(key) ? (d[key] as string ?? "") : "";

        static List<string> V4(Dictionary<string, object> d)
        {
            var list = new List<string>();
            var arr = d != null && d.ContainsKey("TailscaleIPs") ? d["TailscaleIPs"] as System.Collections.IEnumerable : null;
            if (arr != null) foreach (var x in arr) { var s = x as string; if (s != null && s.Contains(".")) list.Add(s); }
            return list;
        }

        public static TailscaleState Tailscale()
        {
            var exe = TailscaleExe();
            if (exe == null) return new TailscaleState();
            int code;
            var state = ParseTailscale(Run(exe, "status --json", 6000, out code) ?? "");
            state.Installed = true;
            return state;
        }

        public static List<Peer> WindowsPeers(TailscaleState ts) => ts.Peers.Where(p => p.Os == "windows").ToList();

        // ---- saved laptops ----

        public static List<Laptop> Load()
        {
            try
            {
                using (var f = File.OpenRead(FilePath))
                {
                    var list = (List<Laptop>)new DataContractJsonSerializer(typeof(List<Laptop>)).ReadObject(f);
                    return list.Where(x => x != null && !string.IsNullOrEmpty(x.Name) && HostRe.IsMatch(x.Host ?? "") && UserRe.IsMatch(x.User ?? "")).ToList();
                }
            }
            catch (Exception ex) when (ex is IOException || ex is SerializationException || ex is UnauthorizedAccessException) { return new List<Laptop>(); }
        }

        static void Save(List<Laptop> items)
        {
            Directory.CreateDirectory(Dir);
            var tmp = FilePath + ".tmp";
            using (var f = File.Create(tmp)) new DataContractJsonSerializer(typeof(List<Laptop>)).WriteObject(f, items);
            if (File.Exists(FilePath)) File.Delete(FilePath);
            File.Move(tmp, FilePath);
        }

        public static bool Valid(string host, string user) => HostRe.IsMatch(host ?? "") && UserRe.IsMatch(user ?? "");

        public static void Add(string name, string user, string host)
        {
            if (!HostRe.IsMatch(host ?? "")) throw new ArgumentException("That address does not look right.");
            if (!UserRe.IsMatch(user ?? "")) throw new ArgumentException("Type the Windows user name exactly as it appears on that laptop.");
            if (IsThisLaptop(host)) throw new ArgumentException("That is the laptop you are on. Use the other laptop's address.");
            var old = Load().FirstOrDefault(x => x.Name == name);   // setting up again keeps the choices
            var items = Load().Where(x => x.Name != name).ToList();
            items.Add(new Laptop { Name = string.IsNullOrEmpty(name) ? host : name, User = user, Host = host, Sound = old?.Sound, Mic = old?.Mic ?? false });
            Save(items);
        }

        public static string SoundLabel(Laptop item) => item.Sound == "here" ? "This laptop" : item.Sound == "there" ? "That laptop" : "Auto";

        /// <summary>Auto, then This laptop, then That laptop, and round again.</summary>
        public static void NextSound(Laptop item)
        {
            item.Sound = item.Sound == "here" ? "there" : item.Sound == "there" ? null : "here";
            Change(item.Name, x => x.Sound = item.Sound);
        }

        public static void ToggleMic(Laptop item)
        {
            item.Mic = !item.Mic;
            Change(item.Name, x => x.Mic = item.Mic);
        }

        static void Change(string name, Action<Laptop> change)
        {
            var items = Load();
            foreach (var x in items.Where(x => x.Name == name)) change(x);
            Save(items);
        }

        public static void Remove(string name) => Save(Load().Where(x => x.Name != name).ToList());

        // ---- key + setup line ----

        static string SshExe(string name)
        {
            var sys = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", name);
            return File.Exists(sys) ? sys : FindOnPath(name);
        }

        /// <summary>This laptop's public key for controlling others (made once; the private half never leaves %APPDATA%\Daelink).</summary>
        public static string EnsureKey()
        {
            Directory.CreateDirectory(Dir);
            if (!File.Exists(KeyPath))
            {
                var keygen = SshExe("ssh-keygen.exe");
                int code;
                if (keygen != null) Run(keygen, "-t ed25519 -N \"\" -C daelink-" + Environment.MachineName + " -f \"" + KeyPath + "\"", 20000, out code);
                if (keygen == null || !File.Exists(KeyPath))
                    throw new InvalidOperationException("Could not make a key: is the OpenSSH Client installed? (Settings > Apps > Optional features)");
            }
            var pub = File.ReadAllText(KeyPath + ".pub").Trim();
            if (!PubKeyRe.IsMatch(pub)) throw new InvalidOperationException("The saved key looks wrong. Delete " + KeyPath + " and try again.");
            return pub;
        }

        /// <summary>The bundled setup script with this laptop's key already filled in.</summary>
        public static string SetupScript(string pubkey)
        {
            if (!PubKeyRe.IsMatch(pubkey)) throw new ArgumentException("bad public key");
            string text;
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("setup.ps1"))
            {
                if (s == null) throw new InvalidOperationException("The setup script is missing from this build.");
                using (var r = new StreamReader(s, Encoding.UTF8)) text = r.ReadToEnd();
            }
            const string marker = "[string]$PublicKey";
            if (text.Split(new[] { marker }, StringSplitOptions.None).Length != 2) throw new InvalidOperationException("setup script changed shape");
            return text.Replace(marker, "[string]$PublicKey='" + pubkey + "'");
        }

        /// <summary>Serves the setup script for a few minutes, on this laptop's Tailscale address only, so the other laptop
        /// can fetch it with one pasted line. Nothing else is served.</summary>
        public sealed class SetupServer : IDisposable
        {
            readonly TcpListener listener;
            readonly byte[] script;
            readonly Timer timer;
            public readonly ManualResetEvent Fetched = new ManualResetEvent(false);
            public readonly string Ip;
            public readonly int Port;

            public SetupServer(string ip, string pubkey)
            {
                script = Encoding.UTF8.GetBytes(SetupScript(pubkey));
                Ip = ip;
                listener = new TcpListener(IPAddress.Parse(ip), 0);
                listener.Start();
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var t = new Thread(Loop) { IsBackground = true };
                t.Start();
                timer = new Timer(_ => Dispose(), null, 900 * 1000, Timeout.Infinite);
            }

            void Loop()
            {
                while (true)
                {
                    TcpClient c;
                    try { c = listener.AcceptTcpClient(); }
                    catch (Exception ex) when (ex is SocketException || ex is ObjectDisposedException || ex is InvalidOperationException) { return; }
                    ThreadPool.QueueUserWorkItem(_ => Serve(c));
                }
            }

            void Serve(TcpClient c)
            {
                using (c)
                {
                    try
                    {
                        c.ReceiveTimeout = c.SendTimeout = 5000;
                        var ns = c.GetStream();
                        var buf = new byte[1024];
                        int n = ns.Read(buf, 0, buf.Length);
                        var first = Encoding.ASCII.GetString(buf, 0, Math.Max(n, 0)).Split('\r', '\n')[0];
                        if (first != "GET /s HTTP/1.1" && first != "GET /s HTTP/1.0")
                        {
                            var nf = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                            ns.Write(nf, 0, nf.Length);
                            return;
                        }
                        var head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: " + script.Length + "\r\nConnection: close\r\n\r\n");
                        ns.Write(head, 0, head.Length);
                        ns.Write(script, 0, script.Length);
                        Fetched.Set();
                    }
                    catch (IOException) { }
                    catch (SocketException) { }
                    catch (ObjectDisposedException) { }
                }
            }

            /// <summary>The one line to paste into PowerShell (as administrator) on the other laptop.</summary>
            public string Line() => "& ([scriptblock]::Create((irm http://" + Ip + ":" + Port + "/s)))";

            public void Dispose()
            {
                timer.Dispose();
                try { listener.Stop(); } catch (SocketException) { }
            }
        }

        // ---- checks and actions ----

        public static bool PortOpen(string host, int port, int timeoutMs)
        {
            try
            {
                using (var c = new TcpClient())
                {
                    var r = c.BeginConnect(host, port, null, null);
                    if (!r.AsyncWaitHandle.WaitOne(timeoutMs)) return false;
                    c.EndConnect(r);
                    return true;
                }
            }
            catch (SocketException) { return false; }
        }

        /// <summary>Is this address the laptop Daelink is running on?</summary>
        public static bool IsThisLaptop(string host)
        {
            if (!IPAddress.TryParse(host ?? "", out var ip)) return string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
            return IPAddress.IsLoopback(ip) || System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(n => n.GetIPProperties().UnicastAddresses).Any(a => a.Address.Equals(ip));
        }

        static string SshArgs(Laptop item, string extra)
            => "-i \"" + KeyPath + "\" -o IdentitiesOnly=yes -o StrictHostKeyChecking=accept-new -o ServerAliveInterval=30 " + extra + item.User + "@" + item.Host;

        public const string Refused = "Login refused: run the setup line on that laptop again";
        const int LoginSeconds = 30;   // a good sign-in took 18 s on busy Wi-Fi

        /// <summary>Null when signing in works, else what happened. Refused only when that laptop really said no.</summary>
        public static string LoginProblem(Laptop item)
        {
            var ssh = SshExe("ssh.exe");
            if (ssh == null) return "The OpenSSH Client is not installed (Settings > Apps > Optional features).";
            var o = Run(ssh, SshArgs(item, "-o BatchMode=yes -o ConnectTimeout=8 ") + " \"echo ok\"", LoginSeconds * 1000, out var code, out var errors);
            if (o == null) return "Signing in did not finish within " + LoginSeconds + " seconds. The network may be slow: try again.";
            if (code == 0 && o.Contains("ok")) return null;
            if (errors.Contains("Permission denied")) return Refused;
            var said = errors.Split('\n').Select(x => x.Trim()).LastOrDefault(x => x.Length > 0 && !x.StartsWith("**"));
            return "Could not sign in: " + (said ?? "ssh ended with code " + code);
        }

        public static bool CanLogin(Laptop item) => LoginProblem(item) == null;

        static readonly Regex ShareKeyRe = new Regex("^[0-9a-f]{32}$");

        /// <summary>The other laptop's screen sharing key, read over the paired SSH link so nobody has to copy it.</summary>
        public static string ShareKey(Laptop item)
        {
            var ssh = SshExe("ssh.exe");
            if (ssh == null) throw new InvalidOperationException("The OpenSSH Client is not installed (Settings > Apps > Optional features).");
            int code;
            var o = Run(ssh, SshArgs(item, "-o BatchMode=yes -o ConnectTimeout=8 ") + " \"cmd /c type %APPDATA%\\Daelink\\share.key\"", LoginSeconds * 1000, out code);
            var key = (o ?? "").Trim();
            if (code != 0 || !ShareKeyRe.IsMatch(key)) throw new InvalidOperationException("Could not get the sharing key from " + item.Name + ".");
            return key;
        }

        /// <summary>Opens the other laptop's screen in its own window.</summary>
        public static void OpenScreen(Laptop item)
            => Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--view \"" + item.Name.Replace("\"", "") + "\"") { UseShellExecute = false });

        /// <summary>Uses this laptop's keyboard and mouse on the other one.</summary>
        public static void ShareKeys(Laptop item)
            => Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--keys \"" + item.Name.Replace("\"", "") + "\"") { UseShellExecute = false });

        public static int RdpPort(string host) => RdpPorts.FirstOrDefault(p => PortOpen(host, p, 2000));

        /// <summary>One line per link: (ok, text), with what to do when it is broken.</summary>
        public static List<Tuple<bool, string>> Check(Laptop item)
        {
            var o = new List<Tuple<bool, string>>();
            if (IsThisLaptop(item.Host))
            {
                o.Add(Tuple.Create(false, "This is the laptop you are on. You can remove this card."));
                return o;
            }
            if (!PortOpen(item.Host, 22, 4000))
            {
                o.Add(Tuple.Create(false, "Cannot reach " + item.Name + ". Is it on, online, and signed in to the same Tailscale account?"));
                return o;
            }
            o.Add(Tuple.Create(true, "Reachable over Tailscale"));
            var problem = LoginProblem(item);
            o.Add(Tuple.Create(problem == null, problem ?? "Terminal login works"));
            int p = RdpPort(item.Host);
            o.Add(Tuple.Create(p != 0, p != 0 ? "Remote Desktop ready" : "Remote Desktop is off (Windows Home cannot host it)"));
            bool shares = PortOpen(item.Host, ShareScreen.Port, 2000);
            o.Add(Tuple.Create(shares, shares ? "Screen sharing ready" : "Screen sharing is off: click Share this screen there"));
            return o;
        }

        public static void OpenTerminal(Laptop item)
        {
            var ssh = SshExe("ssh.exe");
            if (ssh == null) throw new InvalidOperationException("The OpenSSH Client is not installed (Settings > Apps > Optional features).");
            Process.Start(new ProcessStartInfo(ssh, SshArgs(item, "")) { UseShellExecute = true });
        }

        /// <summary>The Remote Desktop file. audiomode 1 plays on the other computer, 0 brings sound here.</summary>
        static string RdpFile(Laptop item, int port, bool headset)
        {
            bool auto = item.Sound != "here" && item.Sound != "there";
            bool there = item.Sound == "there" || (auto && headset);
            // With sound there, that computer uses its own microphone.
            return "full address:s:" + item.Host + ":" + port + "\r\nusername:s:" + item.User + "\r\nprompt for credentials:i:1\r\n"
                + "audiomode:i:" + (there ? 1 : 0) + "\r\naudiocapturemode:i:" + (item.Mic && !there ? 1 : 0) + "\r\n";
        }

        const string HeadsetScript = "$ProgressPreference='SilentlyContinue';"
            + @"$a=Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render' | "
            + "Where-Object { (Get-ItemProperty $_.PSPath).DeviceState -eq 1 -and "
            + @"(Get-ItemProperty ($_.PSPath + '\Properties')).'{a45c254e-df1c-4efd-8020-67d146a850e0},24' -like 'BTH*' };"
            + "'bluetooth=' + [int][bool]$a";

        /// <summary>Whether that laptop has a Bluetooth headset or speaker connected. False when it cannot be asked.</summary>
        static bool HasHeadset(Laptop item)
        {
            var ssh = SshExe("ssh.exe");
            if (ssh == null) return false;
            var script = Convert.ToBase64String(Encoding.Unicode.GetBytes(HeadsetScript));
            var o = Run(ssh, SshArgs(item, "-o BatchMode=yes -o ConnectTimeout=8 ") + " \"powershell -NoProfile -OutputFormat Text -EncodedCommand " + script + "\"", LoginSeconds * 1000, out var code);
            return o != null && code == 0 && o.Contains("bluetooth=1");
        }

        public static void OpenDesktop(Laptop item)
        {
            int port = RdpPort(item.Host);
            if (port == 0) port = 3389;
            var rdp = Path.Combine(Path.GetTempPath(), "daelink-" + Regex.Replace(item.Name, @"[^A-Za-z0-9\-]", "_") + ".rdp");
            bool auto = item.Sound != "here" && item.Sound != "there";
            File.WriteAllText(rdp, RdpFile(item, port, auto && HasHeadset(item)));
            Process.Start(new ProcessStartInfo(rdp) { UseShellExecute = true });
        }

        /// <summary>Opens Tailscale's download page, or its sign-in when it is installed. The user sees every step.</summary>
        public static void SetupLink()
        {
            var exe = TailscaleExe();
            if (exe == null) Process.Start(new ProcessStartInfo("https://tailscale.com/download/windows") { UseShellExecute = true });
            else Process.Start(new ProcessStartInfo("cmd.exe", "/k \"\"" + exe + "\" up\"") { UseShellExecute = true });
        }
    }
}
