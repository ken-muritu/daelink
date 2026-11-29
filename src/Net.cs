using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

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
