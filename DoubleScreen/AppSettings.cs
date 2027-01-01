using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Serialization;
using DoubleScreen.Core;
using DoubleScreen.Input;

namespace DoubleScreen
{
    public sealed class AppSettings
    {
        public const int DefaultPort = 24800;

        public Role Role = Role.Controller;
        public bool Listen;
        public string Host = "127.0.0.1";
        public int Port = DefaultPort;
        public Side OtherScreen = Side.Right;
        public bool EdgeSwitching = true;
        public string SwitchHotkey = Hotkey.Default;
        public double PointerSpeed = 1.0;
        /// <summary>Copy on one PC, paste on the other.</summary>
        public bool ShareClipboard = true;
        /// <summary>The controlled PC does not go to sleep, so that it can always be reached.</summary>
        public bool KeepAwake = true;
        /// <summary>The user does not want the helper, so do not ask again.</summary>
        public bool HelperDeclined;
        /// <summary>The pairing code, encrypted for the current Windows user.</summary>
        public string ProtectedCode = "";

        [XmlIgnore]
        public string Code
        {
            get
            {
                if (string.IsNullOrEmpty(ProtectedCode)) return "";
                try
                {
                    return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(ProtectedCode), null, DataProtectionScope.CurrentUser));
                }
                catch (CryptographicException) { return ""; } // settings copied from another PC or user
                catch (FormatException) { return ""; }
            }
            set
            {
                ProtectedCode = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
            }
        }

        /// <summary>Null when everything needed to start is filled in, otherwise what to fix.</summary>
        public string Problem()
        {
            if (!Listen && string.IsNullOrWhiteSpace(Host)) return "Enter the address to connect to.";
            if (Port < 1 || Port > 65535) return "The port must be a number from 1 to 65535.";
            if (SecureChannel.NormalizeCode(Code).Length == 0) return "Enter the pairing code, or create one and copy it to the other PC.";
            Hotkey hotkey = Hotkey.Parse(SwitchHotkey);
            if (hotkey == null || !hotkey.IsSafe) return "Choose a switch shortcut that includes Ctrl, Alt or Win.";
            return null;
        }

        public static AppSettings Load(string path)
        {
            try
            {
                using (var f = File.OpenRead(path)) return (AppSettings)new XmlSerializer(typeof(AppSettings)).Deserialize(f);
            }
            catch (IOException) { }                 // first run
            catch (InvalidOperationException ex) { Log.Write("Settings file is damaged, using defaults: " + ex.Message); }
            return new AppSettings();
        }

        public void Save(string path)
        {
            string temp = path + ".tmp";
            using (var f = File.Create(temp)) new XmlSerializer(typeof(AppSettings)).Serialize(f, this);
            if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
        }
    }
}
