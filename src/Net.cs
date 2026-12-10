using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace Daelink
{
    /// <summary>
    /// The phone is the default gateway on its USB tether (RNDIS) and Wi-Fi hotspot networks.
    /// Reads the adapters directly; Get-NetIPConfiguration took ~12 s on the target laptop.
    /// </summary>
    static class Net
    {
        static bool IsTether(NetworkInterface n) => n.Description.IndexOf("NDIS", StringComparison.OrdinalIgnoreCase) >= 0;
        static bool IsWifi(NetworkInterface n) => n.Name == "Wi-Fi";
        static bool IsBluetooth(NetworkInterface n) => n.Description.IndexOf("Bluetooth", StringComparison.OrdinalIgnoreCase) >= 0;

        static IEnumerable<string> Gateways(NetworkInterface n)
        {
            try
            {
                return n.GetIPProperties().GatewayAddresses
                    .Where(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))
                    .Select(g => g.Address.ToString())
                    .ToList();
            }
            catch { return Enumerable.Empty<string>(); }
        }

        static IEnumerable<NetworkInterface> Up() =>
            NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up);

        /// <summary>Phone addresses the laptop can reach, USB tether first.</summary>
        public static List<string> PhoneIPs(bool tetherOnly = false) =>
            Up().Where(n => IsTether(n) || (!tetherOnly && IsWifi(n)))
                .OrderBy(n => IsTether(n) ? 0 : 1)
                .SelectMany(Gateways)
                .Distinct()
                .ToList();

        [DataContract]
        sealed class TailscaleStatus { [DataMember] public Dictionary<string, TailscalePeer> Peer { get; set; } }

        [DataContract]
        sealed class TailscalePeer
        {
            [DataMember] public string OS { get; set; }
            [DataMember] public bool Online { get; set; }
            [DataMember] public List<string> TailscaleIPs { get; set; }
        }

        /// <summary>IPv4 addresses of the Android devices that are online in this PC's Tailscale network.</summary>
        public static List<string> TailscalePhoneIPs()
        {
            try
            {
                var exe = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
                var psi = new ProcessStartInfo(System.IO.File.Exists(exe) ? exe : "tailscale", "status --json")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    StandardOutputEncoding = Encoding.UTF8,
                };
                using (var p = Process.Start(psi))
                {
                    var output = p.StandardOutput.ReadToEndAsync();
                    if (!p.WaitForExit(5000)) { p.Kill(); return new List<string>(); }
                    var json = new DataContractJsonSerializer(typeof(TailscaleStatus),
                        new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });
                    using (var data = new System.IO.MemoryStream(Encoding.UTF8.GetBytes(output.Result)))
                    {
                        var status = (TailscaleStatus)json.ReadObject(data);
                        return (status.Peer?.Values ?? Enumerable.Empty<TailscalePeer>())
                            .Where(x => x.OS == "android" && x.Online)
                            .SelectMany(x => x.TailscaleIPs ?? new List<string>())
                            .Where(ip => ip.Contains("."))
                            .ToList();
                    }
                }
            }
            catch { return new List<string>(); } // Tailscale not installed, not running or not signed in.
        }

        /// <summary>One line describing which links to the phone are up.</summary>
        public static string Links()
        {
            var up = Up().ToList();
            string Show(string name, Func<NetworkInterface, bool> match)
            {
                var gw = up.Where(match).SelectMany(Gateways).FirstOrDefault();
                return name + ": " + (gw != null ? "on" : "off");
            }
            return Show("USB tether", IsTether) + "   " + Show("Wi-Fi", IsWifi) + "   " + Show("Bluetooth", IsBluetooth);
        }
    }
}
