using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using Microsoft.Win32;

namespace Daelink
{
    /// <summary>Saved in %APPDATA%\Daelink\settings.json.</summary>
    [DataContract]
    sealed class Settings
    {
        /// <summary>"pc" (scrcpy forwards the sound) or "phone" (--no-audio).</summary>
        [DataMember(Name = "sound")] public string Sound = "pc";
        /// <summary>Title of the phone window.</summary>
        [DataMember(Name = "title")] public string Title = "Phone";
        // Stored as opt-outs so a missing value (older settings file) means the feature is on.
        [DataMember(Name = "keepPhoneScreenOn")] public bool KeepPhoneScreenOn;
        [DataMember(Name = "noNotifications")] public bool NoNotifications;
        [DataMember(Name = "noCodeCopy")] public bool NoCodeCopy;
        [DataMember(Name = "noUpdateCheck")] public bool NoUpdateCheck;
        [DataMember(Name = "noAutoUpdate")] public bool NoAutoUpdate;
        /// <summary>The first-run question has been answered (or dismissed).</summary>
        [DataMember(Name = "welcomed")] public bool Welcomed;
        /// <summary>Azure VM control link (see Vms.cs); empty until pasted.</summary>
        [DataMember(Name = "vmControl")] public string VmControl { get; set; }
        /// <summary>Skip the fingerprint + Windows Hello check even when the companion app is on the phone.</summary>
        [DataMember(Name = "noFingerprint")] public bool NoFingerprint { get; set; }
        /// <summary>Device public keys (base64 SubjectPublicKeyInfo) of phones linked with a fingerprint.</summary>
        /// <summary>Files window: last laptop folder, phone folder and phone place used.</summary>
        [DataMember(Name = "saveTo")] public string SaveTo { get; set; }
        [DataMember(Name = "sendTo")] public string SendTo { get; set; }
        [DataMember(Name = "lastPlace")] public string LastPlace { get; set; }
        [DataMember(Name = "filesThumbs")] public bool FilesThumbs { get; set; }
        [DataMember(Name = "filesPreview")] public bool FilesPreview { get; set; }
        /// <summary>Serial number of the phone last connected by cable, so another phone on the tailnet is left alone.</summary>
        [DataMember(Name = "phoneId")] public string PhoneId { get; set; }
        [DataMember(Name = "phoneKeys")] public System.Collections.Generic.List<string> PhoneKeys;

        static readonly string File_ = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Daelink", "settings.json");

        public static Settings Load()
        {
            Settings s = null;
            try
            {
                using (var f = File.OpenRead(File_))
                    s = (Settings)new DataContractJsonSerializer(typeof(Settings)).ReadObject(f);
            }
            catch { }
            s = s ?? new Settings();
            // The serializer skips field initialisers, so fill gaps here.
            if (s.Sound != "phone") s.Sound = "pc";
            if (string.IsNullOrWhiteSpace(s.Title)) s.Title = "Phone";
            return s;
        }

        public void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File_));
            using (var f = File.Create(File_))
                new DataContractJsonSerializer(typeof(Settings)).WriteObject(f, this);
        }

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public static bool StartWithWindows
        {
            get
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k?.GetValue("Daelink") is string;
            }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value) k.SetValue("Daelink", "\"" + System.Windows.Forms.Application.ExecutablePath + "\" --tray");
                    else k.DeleteValue("Daelink", false);
                }
            }
        }
    }
}
