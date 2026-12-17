using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace Daelink
{
    /// <summary>
    /// Azure VMs: talks to the VM control service on the laptop that holds the Remote Desktop windows (see docs/vms.md).
    /// The service answers on that laptop's Tailscale address and wants a secret token in every request. Daelink keeps one
    /// link, "http://100.x.y.z:8765/?t=TOKEN", in settings and uses it for status, open and reconnect.
    /// </summary>
    static class Vms
    {
        static readonly Regex LinkRe = new Regex(@"^http://([A-Za-z0-9][A-Za-z0-9.\-]{0,252})(?::(\d{2,5}))?/?\?t=([A-Za-z0-9]{16,128})$");
        const int TimeoutMs = 8000;

        public sealed class Vm { public string Name; public bool Up; }
        public sealed class State { public List<Vm> Vms = new List<Vm>(); public bool Paused; }

        /// <summary>Base url and token from a pasted link, or null when it does not look like one.</summary>
        public static Tuple<string, string> Parse(string link)
        {
            var m = LinkRe.Match((link ?? "").Trim());
            if (!m.Success) return null;
            int port;
            if (m.Groups[2].Success && (!int.TryParse(m.Groups[2].Value, out port) || port < 1 || port > 65535)) return null;
            var baseUrl = "http://" + m.Groups[1].Value + (m.Groups[2].Success ? ":" + m.Groups[2].Value : "");
            return Tuple.Create(baseUrl, m.Groups[3].Value);
        }

        public static string PageUrl(string link)
        {
            var p = Parse(link);
            return p == null ? null : p.Item1 + "/?t=" + p.Item2;
        }

        static string Call(string link, string path, string vm = null)
        {
            var p = Parse(link);
            if (p == null) throw new InvalidOperationException("That is not a VM control link.");
            var url = p.Item1 + "/api/" + path + "?t=" + p.Item2 + (vm != null ? "&vm=" + Uri.EscapeDataString(vm) : "");
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Timeout = TimeoutMs; req.ReadWriteTimeout = TimeoutMs;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var rd = new StreamReader(resp.GetResponseStream()))
                    return rd.ReadToEnd();
            }
            catch (WebException ex)
            {
                var r = ex.Response as HttpWebResponse;
                if (r != null && (int)r.StatusCode == 403) throw new InvalidOperationException("The VM service refused the link (wrong or old token).");
                if (r != null) throw new InvalidOperationException("The VM service answered " + (int)r.StatusCode + ".");
                throw new InvalidOperationException("Cannot reach the VM service. Is that laptop on and on Tailscale?");
            }
        }

        public static State Status(string link)
        {
            var d = new JavaScriptSerializer().DeserializeObject(Call(link, "status")) as Dictionary<string, object>;
            if (d == null) throw new InvalidOperationException("The VM service sent something unexpected.");
            var st = new State { Paused = d.ContainsKey("paused") && d["paused"] is bool && (bool)d["paused"] };
            var list = d.ContainsKey("vms") ? d["vms"] as System.Collections.IEnumerable : null;
            if (list != null)
                foreach (var o in list.OfType<Dictionary<string, object>>())
                    st.Vms.Add(new Vm { Name = o.ContainsKey("name") ? Convert.ToString(o["name"]) : "?", Up = o.ContainsKey("up") && o["up"] is bool && (bool)o["up"] });
            return st;
        }

        public static string Summary(State st)
        {
            var up = st.Vms.Count(v => v.Up);
            var text = up + " of " + st.Vms.Count + " connected";
            var down = st.Vms.Where(v => !v.Up).Select(v => v.Name).ToList();
            if (down.Count > 0) text += " (down: " + string.Join(", ", down) + ")";
            if (st.Paused) text += ". Watchdog paused";
            return text;
        }

        public static void OpenAll(string link) => Call(link, "open");
        public static void Reconnect(string link, string name) => Call(link, "reconnect", name);
        public static void SetPaused(string link, bool paused) => Call(link, paused ? "pause" : "resume");
    }
}
