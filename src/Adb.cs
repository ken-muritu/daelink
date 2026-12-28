using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace Daelink
{
    sealed class Device
    {
        public string Serial;
        public string State;
        public bool Wifi => Serial.Contains(":") || Serial.Contains("._tcp"); // the latter is wireless debugging by name
        public bool Ready => State == "device";
    }

    /// <summary>Runs scrcpy's bundled adb so the client and server versions always match.</summary>
    static class Adb
    {
        public const int Port = 5555;
        public static string Path;

        public static string Run(params string[] args) => RunWait(20000, args);

        public static string RunWait(int timeoutMs, params string[] args)
        {
            var psi = new ProcessStartInfo(Path, Quote(args))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = System.IO.Path.GetDirectoryName(Path),
            };
            using (var p = Process.Start(psi))
            {
                var o = p.StandardOutput.ReadToEndAsync();
                var e = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch { }
                    return "";
                }
                // "adb start-server" leaves a daemon that can hold the pipes open; don't wait for it.
                Task.WaitAll(new Task[] { o, e }, 2000);
                return ((o.IsCompleted ? o.Result : "") + (e.IsCompleted ? e.Result : "")).Trim();
            }
        }

        public static string Quote(IEnumerable<string> args) =>
            string.Join(" ", args.Select(a => a.IndexOfAny(new[] { ' ', '"', '\t' }) < 0 && a.Length > 0
                ? a
                : "\"" + a.Replace("\"", "\\\"") + "\""));

        public static List<Device> Devices() =>
            Run("devices").Split('\n')
                .Select(l => l.Trim())
                .Where(l => l.Contains("\t"))
                .Select(l => { var p = l.Split('\t'); return new Device { Serial = p[0].Trim(), State = p[1].Trim() }; })
                // Other phones open from their own list; they are never "your phone".
                .Where(d => !OtherPhones.Load().Any(o => o.Address == d.Serial))
                .ToList();

        public static bool Connect(string ip) => Run("connect", ip + ":" + Port).Contains("connected to");

        /// <summary>True when something listens on the phone's debugging port there. A router does not, so it is never tried.</summary>
        public static bool Answers(string ip)
        {
            try
            {
                using (var c = new TcpClient()) return c.ConnectAsync(ip, Port).Wait(1500) && c.Connected;
            }
            catch (Exception ex) when (ex is AggregateException || ex is SocketException) { return false; }
        }

        public static string Shell(string serial, string command) => Run("-s", serial, "shell", command);

        /// <summary>Any device adb can talk to, preferring the one already mirrored.</summary>
        public static string AnyReady(string preferred)
        {
            var ready = Devices().Where(d => d.Ready).ToList();
            if (preferred != null && ready.Any(d => d.Serial == preferred)) return preferred;
            return ready.FirstOrDefault()?.Serial;
        }
    }
}
