using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Daelink
{
    sealed class PhoneNotice
    {
        public string Package, Title, Text;
        /// <summary>A one-time code or M-Pesa transaction code found in the text, or null.</summary>
        public string Code;
        public string CodeKind;
    }

    /// <summary>
    /// Reads the phone's notifications over adb (dumpsys notification --noredact), so no app is needed on the phone.
    /// Nothing is stored: only a hash of what was already shown is kept in memory to avoid repeats.
    /// </summary>
    static class Notifier
    {
        static readonly HashSet<int> seen = new HashSet<int>();
        static bool primed;
        static readonly string[] Skip = { "android", "com.android.systemui", "com.android.vending", "com.android.bluetooth" };

        // FLAG_ONGOING_EVENT | FLAG_FOREGROUND_SERVICE | FLAG_GROUP_SUMMARY
        const int Quiet = 0x2 | 0x40 | 0x200;

        public static void Reset() { seen.Clear(); primed = false; }

        /// <summary>New notifications since the last call. The first call only learns what is already there.</summary>
        public static List<PhoneNotice> Poll(string serial)
        {
            var dump = Adb.RunWait(15000, "-s", serial, "shell", "dumpsys", "notification", "--noredact");
            var found = Parse(dump);
            var fresh = new List<PhoneNotice>();
            foreach (var n in found)
            {
                int h = (n.Package + "\u0001" + n.Title + "\u0001" + n.Text).GetHashCode();
                if (seen.Add(h) && primed) fresh.Add(n);
            }
            if (seen.Count > 5000) seen.Clear();
            primed = true;
            return fresh;
        }

        public static List<PhoneNotice> Parse(string dump)
        {
            var list = new List<PhoneNotice>();
            foreach (var block in Regex.Split(dump, @"NotificationRecord\(0x").Skip(1))
            {
                var pkg = Regex.Match(block, @"pkg=(\S+)").Groups[1].Value;
                if (pkg == "" || Skip.Contains(pkg)) continue;
                var flags = Regex.Match(block, @"\n\s+flags=0x([0-9a-fA-F]+)");
                if (flags.Success && (Convert.ToInt32(flags.Groups[1].Value, 16) & Quiet) != 0) continue;
                var title = Extra(block, "title");
                var text = Extra(block, "bigText");
                if (text == "") text = Extra(block, "text");
                if (title == "" && text == "") continue;
                var n = new PhoneNotice { Package = pkg, Title = title, Text = text };
                FindCode(n);
                list.Add(n);
            }
            return list;
        }

        static string Extra(string block, string name)
        {
            var m = Regex.Match(block, @"android\." + name + @"=\w+ \((.*)\)\s*$", RegexOptions.Multiline);
            return m.Success ? m.Groups[1].Value.Trim() : "";
        }

        static readonly Regex MpesaCode = new Regex(@"\b([A-Z0-9]{10})\s+Confirmed", RegexOptions.Compiled);
        static readonly Regex OtpHint = new Regex(@"\b(code|otp|one[- ]time|verification|verify|passcode|pin|token|login)\b",
                                                  RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex OtpDigits = new Regex(@"(?<!\d|\d[.,])(\d{4,8})(?!\d|[.,]\d)", RegexOptions.Compiled);

        /// <summary>M-Pesa transaction codes first, then one-time codes (4-8 digits next to words like "code" or "OTP").</summary>
        public static void FindCode(PhoneNotice n)
        {
            var all = n.Title + " " + n.Text;
            var mp = MpesaCode.Match(all);
            if (mp.Success) { n.Code = mp.Groups[1].Value; n.CodeKind = "M-Pesa"; return; }
            if (!OtpHint.IsMatch(all)) return;
            var d = OtpDigits.Match(n.Text);
            if (!d.Success) d = OtpDigits.Match(n.Title);
            if (d.Success) { n.Code = d.Groups[1].Value; n.CodeKind = "Code"; }
        }

        /// <summary>A friendly app name from the package, e.g. com.whatsapp → WhatsApp.</summary>
        public static string AppName(string pkg)
        {
            switch (pkg)
            {
                case "com.whatsapp": return "WhatsApp";
                case "com.whatsapp.w4b": return "WhatsApp Business";
                case "com.google.android.apps.messaging":
                case "com.samsung.android.messaging": return "Messages";
                case "com.google.android.gm": return "Gmail";
                case "com.instagram.android": return "Instagram";
                case "com.zhiliaoapp.musically": return "TikTok";
                case "org.telegram.messenger": return "Telegram";
                case "com.google.android.apps.tachyon": return "Meet";
            }
            var last = pkg.Split('.').Last();
            return last.Length > 0 ? char.ToUpper(last[0]) + last.Substring(1) : pkg;
        }
    }
}
