using System;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Windows.Security.Credentials.UI;

namespace Daelink
{
    /// <summary>
    /// Fingerprint-confirmed linking, used when the Daelink companion app is on the phone.
    ///
    /// A laptop the phone already trusts connects straight away. For a new link: Windows Hello on the laptop first,
    /// then the companion app asks for the fingerprint, signs "daelink-link-v1|laptop id|nonce" with its Keystore key
    /// and writes the answer to its files folder, which we read over adb and verify here. Unlinking on the phone removes
    /// the laptop from trusted.json, so the next connect asks again. Without the companion app, nothing changes.
    /// </summary>
    static class Security
    {
        public const string Package = "tech.daelus.daelink";
        const string Files = "/sdcard/Android/data/" + Package + "/files/";

        [DataContract] sealed class Trusted
        {
            [DataMember(Name = "pub")] public string Pub { get; set; }
            [DataMember(Name = "pcs")] public string[] Pcs { get; set; }
        }

        [DataContract] sealed class LinkResult
        {
            [DataMember(Name = "pc")] public string Pc { get; set; }
            [DataMember(Name = "nonce")] public string Nonce { get; set; }
            [DataMember(Name = "ok")] public bool Ok { get; set; }
            [DataMember(Name = "sig")] public string Sig { get; set; }
            [DataMember(Name = "pub")] public string Pub { get; set; }
            [DataMember(Name = "error")] public string Error { get; set; }
        }

        static string pcId;
        /// <summary>A stable id for this laptop: a hash of the machine name and this PC's adb key.</summary>
        public static string PcId
        {
            get
            {
                if (pcId != null) return pcId;
                var key = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".android", "adbkey.pub");
                var seed = Environment.MachineName + "|" + (File.Exists(key) ? File.ReadAllText(key) : "");
                using (var h = SHA256.Create())
                    pcId = string.Concat(h.ComputeHash(Encoding.UTF8.GetBytes(seed)).Take(16).Select(b => b.ToString("x2")));
                return pcId;
            }
        }

        public static bool CompanionInstalled(string serial) => Adb.Shell(serial, "pm path " + Package).Contains("package:");

        /// <summary>True when the phone may be opened. Blocks while the user confirms; call off the UI thread.</summary>
        public static bool Confirm(string serial, Settings settings, Action<string> status)
        {
            if (settings.NoFingerprint || !CompanionInstalled(serial)) return true;
            if (settings.PhoneKeys == null) settings.PhoneKeys = new System.Collections.Generic.List<string>();

            var trusted = Read<Trusted>(Adb.Shell(serial, "cat " + Files + "trusted.json"));
            if (trusted != null && trusted.Pcs != null && trusted.Pcs.Contains(PcId) && settings.PhoneKeys.Contains(trusted.Pub))
                return true;

            if (!HelloReady())
                status("Windows Hello is not set up on this laptop, so only the phone will be asked. " +
                       "Set up a PIN in Settings > Accounts > Sign-in options for both checks.");
            else status("New link: confirm on this laptop with Windows Hello...");
            if (!WindowsHello("Link this laptop to your phone with Daelink"))
            {
                status("Link cancelled on the laptop. Nothing was opened.");
                return false;
            }

            var nonce = Nonce();
            var name = Regex.Replace(Environment.MachineName, "[^A-Za-z0-9-]", "");
            Adb.Shell(serial, "rm -f " + Files + "link-result.json");
            Adb.Shell(serial, "input keyevent KEYCODE_WAKEUP");
            Adb.Shell(serial, "am start -n " + Package + "/.ConfirmActivity --es pc " + PcId + " --es name " + name + " --es nonce " + nonce);
            status("Now confirm with your fingerprint on the phone...");

            LinkResult r = null;
            for (int i = 0; i < 90 && r == null; i++)
            {
                Thread.Sleep(1000);
                r = Read<LinkResult>(Adb.Shell(serial, "cat " + Files + "link-result.json 2>/dev/null"));
                if (r != null && r.Nonce != nonce) r = null; // an old answer
            }
            Adb.Shell(serial, "rm -f " + Files + "link-result.json");

            if (r == null) { status("No answer from the phone in 90 seconds. Nothing was opened."); return false; }
            if (!r.Ok) { status("Link not confirmed on the phone" + (string.IsNullOrEmpty(r.Error) ? "." : ": " + r.Error)); return false; }
            if (r.Pc != PcId || !Verify(r.Pub, Encoding.UTF8.GetBytes("daelink-link-v1|" + PcId + "|" + nonce), r.Sig))
            {
                status("The phone's answer did not check out. Nothing was opened.");
                return false;
            }
            if (!settings.PhoneKeys.Contains(r.Pub)) { settings.PhoneKeys.Add(r.Pub); settings.Save(); }
            status("Linked. Confirmed by fingerprint.");
            return true;
        }

        static bool HelloReady()
        {
            try { return UserConsentVerifier.CheckAvailabilityAsync().AsTask().Result == UserConsentVerifierAvailability.Available; }
            catch { return false; }
        }

        static bool WindowsHello(string message)
        {
            try
            {
                var avail = UserConsentVerifier.CheckAvailabilityAsync().AsTask().Result;
                if (avail != UserConsentVerifierAvailability.Available) return true; // no Hello on this PC: the phone check still runs
                return UserConsentVerifier.RequestVerificationAsync(message).AsTask().Result == UserConsentVerificationResult.Verified;
            }
            catch { return true; }
        }

        static string Nonce()
        {
            var b = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            return string.Concat(b.Select(x => x.ToString("x2")));
        }

        static T Read<T>(string json) where T : class
        {
            json = (json ?? "").Trim();
            if (!json.StartsWith("{")) return null;
            try
            {
                using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                    return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(ms);
            }
            catch { return null; }
        }

        /// <summary>Checks an Android SHA256withECDSA (DER) signature against a P-256 SubjectPublicKeyInfo.</summary>
        public static bool Verify(string pubB64, byte[] data, string sigB64)
        {
            try
            {
                var spki = Convert.FromBase64String(pubB64);
                if (spki.Length < 65 || spki[spki.Length - 65] != 0x04) return false;
                var blob = new byte[8 + 64];
                BitConverter.GetBytes(0x31534345).CopyTo(blob, 0); // "ECS1": P-256 public key
                BitConverter.GetBytes(32).CopyTo(blob, 4);
                Array.Copy(spki, spki.Length - 64, blob, 8, 64);
                using (var key = CngKey.Import(blob, CngKeyBlobFormat.EccPublicBlob))
                using (var ec = new ECDsaCng(key) { HashAlgorithm = CngAlgorithm.Sha256 })
                    return ec.VerifyData(data, DerToRaw(Convert.FromBase64String(sigB64)));
            }
            catch { return false; }
        }

        static byte[] DerToRaw(byte[] der)
        {
            int i = 2; if (der[1] > 0x80) i += der[1] - 0x80;
            var raw = new byte[64];
            for (int part = 0; part < 2; part++)
            {
                if (der[i++] != 0x02) throw new FormatException();
                int len = der[i++];
                int skip = Math.Max(0, len - 32);
                Array.Copy(der, i + skip, raw, part * 32 + (32 - (len - skip)), len - skip);
                i += len;
            }
            return raw;
        }
    }
}
