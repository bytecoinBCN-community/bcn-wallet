using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Windows.Foundation;
using Windows.Security.Credentials;
using Windows.Security.Cryptography;

namespace BcnWallet
{
    // Windows Hello no longer fits the stored password: the entry must be dropped and the password asked.
    public class HelloLostException : Exception { public HelloLostException() : base(L.T("hello.lost")) { } }

    // Opening a wallet with Windows Hello (face, fingerprint or the Windows PIN).
    // The wallet password is stored encrypted (AES-256-GCM). The key is not stored anywhere: it is the hash of a
    // signature that the Windows Hello key makes over a random challenge. That private key stays in Windows (in the TPM
    // where there is one) and signs only after the user confirms, so the file alone does not give the password.
    // The signature must be the same every time: Windows Hello keys are RSA-2048 with PKCS#1 v1.5, which has no randomness.
    public static class Hello
    {
        const string KeyName = "BCN Wallet";
        const int ChallengeLen = 32, NonceLen = 12, TagLen = 16, SignatureLen = 256;

        public static bool Available()
        {
            try { return Rt.Supported(); } catch { return false; }     // also a Windows without these classes
        }

        // Encrypts the password for this wallet file. Asks the user. null = the user said no.
        public static string Protect(string file, string password)
        {
            var challenge = new byte[ChallengeLen];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(challenge);
            var sig = Rt.Sign(challenge, true);
            if (sig == null) return null;
            try { return Seal(file, password, challenge, sig); }
            finally { Array.Clear(sig, 0, sig.Length); }
        }

        // The password for this wallet file. Asks the user. null = the user said no or chose the password.
        public static string Unprotect(string file, string blob)
        {
            var sig = Rt.Sign(Challenge(blob), false);
            if (sig == null) return null;
            try { return Unseal(file, blob, sig); }
            finally { Array.Clear(sig, 0, sig.Length); }
        }

        public static string Id(string file) { return Path.GetFullPath(file).ToLowerInvariant(); }

        // ------------------------------------------------------------------ the stored entry: challenge | nonce | tag | password

        public static string Seal(string file, string password, byte[] challenge, byte[] sig)
        {
            var nonce = new byte[NonceLen];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(nonce);
            var key = Key(sig); var plain = Encoding.UTF8.GetBytes(password); var tag = new byte[TagLen];
            try
            {
                var cipher = Backup.Gcm.Run(true, key, nonce, Aad(file, challenge), plain, tag);
                var ms = new MemoryStream();
                foreach (var part in new[] { challenge, nonce, tag, cipher }) ms.Write(part, 0, part.Length);
                return Convert.ToBase64String(ms.ToArray());
            }
            finally { Array.Clear(key, 0, key.Length); Array.Clear(plain, 0, plain.Length); }
        }

        public static string Unseal(string file, string blob, byte[] sig)
        {
            var all = Bytes(blob);
            var challenge = Cut(all, 0, ChallengeLen); var nonce = Cut(all, ChallengeLen, NonceLen); var tag = Cut(all, ChallengeLen + NonceLen, TagLen);
            int head = ChallengeLen + NonceLen + TagLen;
            var key = Key(sig);
            try
            {
                var plain = Backup.Gcm.Run(false, key, nonce, Aad(file, challenge), Cut(all, head, all.Length - head), tag);
                if (plain == null) throw new HelloLostException();      // another Hello key, another file or a damaged entry
                try { return new UTF8Encoding(false, true).GetString(plain); }
                finally { Array.Clear(plain, 0, plain.Length); }
            }
            finally { Array.Clear(key, 0, key.Length); }
        }

        static byte[] Challenge(string blob) { return Cut(Bytes(blob), 0, ChallengeLen); }

        static byte[] Bytes(string blob)
        {
            byte[] b;
            try { b = Convert.FromBase64String(blob ?? ""); } catch (FormatException) { throw new HelloLostException(); }
            if (b.Length <= ChallengeLen + NonceLen + TagLen) throw new HelloLostException();
            return b;
        }

        static byte[] Cut(byte[] b, int from, int n) { var r = new byte[n]; Array.Copy(b, from, r, 0, n); return r; }

        static byte[] Key(byte[] sig)
        {
            if (sig == null || sig.Length != SignatureLen) throw new Exception("unexpected Windows Hello signature");
            var head = Encoding.ASCII.GetBytes("BCN Wallet Hello v1\n");
            var all = new byte[head.Length + sig.Length];
            head.CopyTo(all, 0); sig.CopyTo(all, head.Length);
            try { using (var h = SHA256.Create()) return h.ComputeHash(all); }
            finally { Array.Clear(all, 0, all.Length); }
        }

        // the entry belongs to one wallet file: it cannot be moved to another
        static byte[] Aad(string file, byte[] challenge)
        {
            var id = Encoding.UTF8.GetBytes(Id(file));
            var a = new byte[challenge.Length + id.Length];
            challenge.CopyTo(a, 0); id.CopyTo(a, challenge.Length);
            return a;
        }

        // ------------------------------------------------------------------ Windows; apart from the rest, so that a Windows without it fails inside try

        static class Rt
        {
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
            [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);

            [MethodImpl(MethodImplOptions.NoInlining)]
            public static bool Supported() { return Wait(KeyCredentialManager.IsSupportedAsync(), false); }

            // Signature over the data, null when the user declined. Call from a worker thread.
            [MethodImpl(MethodImplOptions.NoInlining)]
            public static byte[] Sign(byte[] data, bool create)
            {
                var r = Wait(KeyCredentialManager.OpenAsync(KeyName), false);
                if (r.Status == KeyCredentialStatus.NotFound)
                {
                    if (!create) throw new HelloLostException();
                    r = Wait(KeyCredentialManager.RequestCreateAsync(KeyName, KeyCredentialCreationOption.FailIfExists), true);
                }
                if (Declined(r.Status)) return null;
                if (r.Status != KeyCredentialStatus.Success) throw new Exception(L.T("hello.failed"));
                var s = Wait(r.Credential.RequestSignAsync(CryptographicBuffer.CreateFromByteArray(data)), true);
                if (Declined(s.Status)) return null;
                if (s.Status == KeyCredentialStatus.NotFound) throw new HelloLostException();
                if (s.Status != KeyCredentialStatus.Success) throw new Exception(L.T("hello.failed"));
                byte[] sig;
                CryptographicBuffer.CopyToByteArray(s.Result, out sig);
                return sig;
            }

            static bool Declined(KeyCredentialStatus s) { return s == KeyCredentialStatus.UserCanceled || s == KeyCredentialStatus.UserPrefersPassword; }

            // Windows opens its confirmation window behind a desktop program, so it is brought to the front once.
            static T Wait<T>(IAsyncOperation<T> op, bool prompt)
            {
                bool front = false;
                var end = DateTime.UtcNow.AddSeconds(prompt ? 180 : 15);
                while (op.Status == AsyncStatus.Started)
                {
                    if (DateTime.UtcNow > end) { op.Cancel(); throw new Exception(L.T("hello.failed")); }
                    if (prompt && !front)
                    {
                        var h = FindWindow("Credential Dialog Xaml Host", null);
                        if (h != IntPtr.Zero) front = SetForegroundWindow(h);
                    }
                    Thread.Sleep(60);
                }
                if (op.Status != AsyncStatus.Completed) throw new Exception(L.T("hello.failed"));
                return op.GetResults();
            }
        }
    }
}
