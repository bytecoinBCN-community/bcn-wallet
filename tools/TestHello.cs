using System;
using System.Security.Cryptography;
using BcnWallet;

// The stored entry of Windows Hello (src\Hello.cs), with an ordinary RSA key in place of the Windows one. No prompts.
static class TestHello
{
    static int bad;
    static void Ok(bool ok, string what) { Console.WriteLine((ok ? "OK   " : "FAIL ") + what); if (!ok) bad++; }
    static bool Lost(Action a) { try { a(); return false; } catch (HelloLostException) { return true; } }

    static byte[] Sign(RSACryptoServiceProvider k, byte[] c) { return k.SignData(c, CryptoConfig.MapNameToOID("SHA256")); }

    public static int Main()
    {
        const string file = @"C:\Wallets\Мій гаманець.wallet", pw = "пароль — pass 🙂 1234";
        var c = new byte[32]; new RNGCryptoServiceProvider().GetBytes(c);
        using (var k1 = new RSACryptoServiceProvider(2048))
        using (var k2 = new RSACryptoServiceProvider(2048))
        {
            var sig = Sign(k1, c);
            Ok(Convert.ToBase64String(sig) == Convert.ToBase64String(Sign(k1, c)), "the signature is the same every time");
            var blob = Hello.Seal(file, pw, c, sig);
            Ok(Hello.Unseal(file, blob, sig) == pw, "the password comes back");
            Ok(Hello.Unseal(@"c:\wallets\..\Wallets\МІЙ гаманець.wallet", blob, sig) == pw, "the same file written another way");
            Ok(Hello.Seal(file, pw, c, sig) != blob, "a new nonce every time");
            Ok(Lost(() => Hello.Unseal(file, blob, Sign(k2, c))), "another Hello key does not open it");
            Ok(Lost(() => Hello.Unseal(@"C:\Wallets\other.wallet", blob, sig)), "the entry does not fit another wallet file");
            var b = Convert.FromBase64String(blob); bool all = true;
            for (int i = 0; i < b.Length; i++) { var x = (byte[])b.Clone(); x[i] ^= 1; if (!Lost(() => Hello.Unseal(file, Convert.ToBase64String(x), sig))) all = false; }
            Ok(all, "any changed byte is noticed (" + b.Length + ")");
            Ok(Lost(() => Hello.Unseal(file, "", sig)) && Lost(() => Hello.Unseal(file, null, sig)) && Lost(() => Hello.Unseal(file, "%%%", sig)) && Lost(() => Hello.Unseal(file, blob.Substring(0, 80), sig)), "an empty, broken or short entry");
            bool refused = false; try { Hello.Seal(file, pw, c, new byte[64]); } catch (Exception) { refused = true; }
            Ok(refused, "a signature of another kind is refused");
            Ok(System.Text.Encoding.UTF8.GetString(b).IndexOf("pass", StringComparison.Ordinal) < 0, "no plain password in the entry");
        }
        Console.WriteLine(bad == 0 ? "RESULT: ALL OK" : "RESULT: " + bad + " FAILED");
        return bad;
    }
}
