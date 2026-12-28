using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Windows.Forms;

namespace Daelink
{
    /// <summary>A phone besides your own, reached over adb on the network: a virtual phone, a spare one.</summary>
    [DataContract]
    sealed class OtherPhone
    {
        [DataMember(Name = "name")] public string Name;
        [DataMember(Name = "address")] public string Address; // host:port
    }

    /// <summary>
    /// Saved in %APPDATA%\Daelink\phones.json. Each one opens in its own window, next to your phone, and
    /// <see cref="Adb.Devices"/> leaves them out so "Connect" never mistakes one for your own phone.
    /// </summary>
    static class OtherPhones
    {
        static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Daelink", "phones.json");

        static readonly Dictionary<string, Process> open = new Dictionary<string, Process>();

        public static List<OtherPhone> Load()
        {
            try
            {
                using (var f = File.OpenRead(FilePath))
                    return ((List<OtherPhone>)new DataContractJsonSerializer(typeof(List<OtherPhone>)).ReadObject(f))
                        .Where(p => p != null && !string.IsNullOrWhiteSpace(p.Name) && IsAddress(p.Address)).ToList();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException)
            {
                return new List<OtherPhone>();
            }
        }

        static void Save(List<OtherPhone> phones)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            using (var f = File.Create(FilePath))
                new DataContractJsonSerializer(typeof(List<OtherPhone>)).WriteObject(f, phones);
        }

        /// <summary>host:port with no spaces, so it is safe to hand to adb.</summary>
        public static bool IsAddress(string address)
        {
            var parts = (address ?? "").Split(':');
            return parts.Length == 2 && parts[0].Length > 0 && parts[0][0] != '-' && !parts[0].Any(char.IsWhiteSpace)
                && int.TryParse(parts[1], out var port) && port > 0 && port < 65536;
        }

        /// <summary>Connects and opens the phone's window. Returns it, or null after saying why not.</summary>
        public static Process Open(OtherPhone phone, string sound, Action<string> status)
        {
            lock (open)
            {
                if (open.TryGetValue(phone.Address, out var running) && !running.HasExited)
                {
                    status(phone.Name + " is already open.");
                    return running;
                }
            }
            status("Connecting to " + phone.Name + "...");
            var answer = Adb.RunWait(15000, "connect", phone.Address);
            if (!answer.Contains("connected to"))
            {
                status(phone.Name + " did not answer at " + phone.Address + ". Is Tailscale on?");
                return null;
            }
            // AAC because an emulated phone often has no Opus encoder.
            var args = new List<string>
            {
                "--serial=" + phone.Address, "--window-title=" + phone.Name,
                "--max-size=800", "--max-fps=30", "--video-bit-rate=1M", "--audio-codec=aac",
            };
            if (sound == "phone") args.Add("--no-audio");
            var psi = new ProcessStartInfo(Mirror.ScrcpyPath, Adb.Quote(args))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(Mirror.ScrcpyPath),
            };
            var icons = Mirror.IconDir();
            if (icons != null) psi.EnvironmentVariables["SCRCPY_ICON_DIR"] = icons;
            var p = Process.Start(psi);
            // scrcpy quits within a few seconds when it cannot show the screen.
            if (p.WaitForExit(4000))
            {
                status("Could not show " + phone.Name + " (scrcpy exit " + p.ExitCode + "). Allow USB debugging on it, then try again.");
                return null;
            }
            lock (open) open[phone.Address] = p;
            status(phone.Name + " is open.");
            return p;
        }

        /// <summary>Fills a menu with the saved phones, then "Add" and "Remove".</summary>
        public static void FillMenu(ToolStripItemCollection items, Action<OtherPhone> openPhone, Action<string> status)
        {
            items.Clear();
            var phones = Load();
            foreach (var phone in phones)
                items.Add(phone.Name, null, (s, e) => openPhone(phone));
            if (phones.Count > 0) items.Add(new ToolStripSeparator());
            items.Add("Add a phone...", null, (s, e) => Add(status));
            if (phones.Count == 0) return;
            var remove = new ToolStripMenuItem("Remove");
            foreach (var phone in phones)
                remove.DropDownItems.Add(phone.Name, null, (s, e) =>
                {
                    Save(Load().Where(x => x.Address != phone.Address).ToList());
                    status("Removed " + phone.Name + ".");
                });
            items.Add(remove);
        }

        static void Add(Action<string> status)
        {
            var name = Microsoft.VisualBasic.Interaction.InputBox("A name for this phone:", "Add a phone").Trim();
            if (name.Length == 0) return;
            var address = Microsoft.VisualBasic.Interaction.InputBox(
                "Its address and debugging port, for example 100.64.0.5:5555", "Add " + name).Trim();
            if (address.Length == 0) return;
            if (!IsAddress(address)) { status("That is not an address with a port."); return; }
            var phones = Load().Where(x => x.Address != address).ToList();
            phones.Add(new OtherPhone { Name = name, Address = address });
            Save(phones);
            status("Added " + name + ".");
        }
    }
}
