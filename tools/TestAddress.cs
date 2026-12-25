using System;
using System.Text;
using BcnWallet;

// The checksum of BCN addresses (src\BcnAddress.cs): Keccak-256 vectors, addresses made by walletd, every single typo.
static class TestAddress
{
    static int bad;
    static void Ok(bool ok, string what) { Console.WriteLine((ok ? "OK   " : "FAIL ") + what); if (!ok) bad++; }
    static string Hash(string s) { return BitConverter.ToString(BcnAddress.Keccak256(Encoding.ASCII.GetBytes(s))).Replace("-", "").ToLowerInvariant(); }

    public static int Main()
    {
        Ok(Hash("") == "c5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470", "Keccak-256 of nothing");
        Ok(Hash("abc") == "4e03657aea45a94fc7d47ba826c8d667c0d1e6e33a64a036ec44f58fa12d6c45", "Keccak-256 of abc");
        string[] good = { HlWallet.MainFederation,      // Amethyst, main net
            "bcnZPvNYRDSeidbRJM5jfc14dbuP1ptNkPNURxGPKeNKAGb393XUif3Uv1kxXr69mVjenDvhczcDuJCMfvok1yxv2zFY2PkK8W",      // the test layer's federation
            "22LM632w9MgRH6U6UivkBBWZjfiruUPhzMzDnFkbSpdSRqVRDRpzGz41Ef9p2qBnRhRcy582FZMgviCHFqccb1uyBTYZUiR" };        // legacy, an empty wallet
        const string al = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
        foreach (var a in good)
        {
            Ok(BcnAddress.ChecksumOk(a), "a real address, " + a.Length + " characters: " + a.Substring(0, 6));
            int passed = 0, n = 0;
            for (int p = 0; p < a.Length; p++) foreach (char c in al)
            {
                if (c == a[p]) continue;
                n++; if (BcnAddress.ChecksumOk(a.Substring(0, p) + c + a.Substring(p + 1))) passed++;
            }
            for (int p = 0; p + 1 < a.Length; p++) if (a[p] != a[p + 1])
            {
                n++; if (BcnAddress.ChecksumOk(a.Substring(0, p) + a[p + 1] + a[p] + a.Substring(p + 2))) passed++;
            }
            Ok(passed == 0, "one wrong character or two swapped ones are noticed (" + n + ")");
            Ok(!BcnAddress.ChecksumOk(a.Substring(1)) && !BcnAddress.ChecksumOk(a.Substring(0, a.Length - 1)), "a cut address is noticed");
        }
        Ok(!BcnAddress.ChecksumOk("") && !BcnAddress.ChecksumOk(null) && !BcnAddress.ChecksumOk("bcn0OIl"), "empty and foreign characters");
        Console.WriteLine(bad == 0 ? "RESULT: ALL OK" : "RESULT: " + bad + " FAILED");
        return bad;
    }
}