using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Web.Script.Serialization;

namespace BcnWallet
{
    // Lets BCN P2P (the Bytecoin Community exchange) send trade deposits from the wallet open here, when the user
    // allows it (Settings -> BCN P2P). walletd listens on a random local port with a random password; while the
    // wallet is open both are written to %LOCALAPPDATA%\BCN Wallet\p2p-link.json, readable by this Windows user only,
    // and the file is removed when the wallet closes or the permission is taken back. BCN P2P reads it when its
    // walletd setting is "bcn-wallet". Whoever reads the file can spend from the wallet, as can BCN P2P.
    public static class P2PLink
    {
        public static string FilePath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BCN Wallet", "p2p-link.json"); }
        }

        public static void Write(string url, string auth, int pid, string address, string net, string walletFile)
        {
            if (Chain.Test) return;     // the file belongs to the normal wallet, which may be running too
            try
            {
                var dir = Path.GetDirectoryName(FilePath);
                Directory.CreateDirectory(dir);
                var json = new JavaScriptSerializer().Serialize(new Dictionary<string, object> {
                    { "url", url }, { "auth", auth }, { "pid", pid }, { "address", address ?? "" }, { "net", net ?? "" },
                    { "wallet", walletFile ?? "" }, { "app", "BCN Wallet" } });
                var tmp = FilePath + ".tmp";
                // only this user (no inherited rights for other accounts), set when the file is created
                var sec = new FileSecurity();
                sec.SetAccessRuleProtection(true, false);
                sec.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.FullControl, AccessControlType.Allow));
                if (File.Exists(tmp)) File.Delete(tmp);
                using (var f = new FileStream(tmp, FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, sec))
                {
                    var b = new UTF8Encoding(false).GetBytes(json);
                    f.Write(b, 0, b.Length);
                }
                if (File.Exists(FilePath)) File.Delete(FilePath);
                File.Move(tmp, FilePath);
            }
            catch { }
        }

        public static void Remove()
        {
            if (Chain.Test) return;
            try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { }
            try { if (File.Exists(FilePath + ".tmp")) File.Delete(FilePath + ".tmp"); } catch { }
        }
    }
}
