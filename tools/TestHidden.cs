// Tests of src\Hidden.cs. Built and run by tools\test-hidden.ps1.
//   TestHidden.exe <hlnative.dll> <hl-vectors.json> [layer api of the TEST network]
// Without the api: the layer's test vectors (SPEC section 11) and the decoy distribution. With it: a new random wallet
// gets faucet coins, pays a second wallet and withdraws; test coins only.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using BcnWallet;

static class TestHidden
{
    static int fails;
    static void Ok(string name, bool cond, string info = "") { Console.WriteLine((cond ? "OK   " : "FAIL ") + name + (info.Length > 0 ? "  [" + info + "]" : "")); if (!cond) fails++; }
    static bool Throws(Action a) { try { a(); return false; } catch (Exception) { return true; } }
    static object[] A(object o) { return ((IEnumerable)o).Cast<object>().ToArray(); }
    static Dictionary<string, object> D(object o) { return (Dictionary<string, object>)o; }
    static byte[] X(object o) { return Hl.Unhex((string)o); }
    static ulong U(object o) { return Convert.ToUInt64(o, CultureInfo.InvariantCulture); }
    static string S(BigInteger k) { return Hl.Hex(Hl.ScBytes(k)); }

    static string vectorsPath;
    static int Main(string[] args)
    {
        try
        {
            HlNative.Load(Path.GetFullPath(args[0]));
            vectorsPath = Path.GetFullPath(args[1]);
        Vectors(D(new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(File.ReadAllText(args[1]))));
            Decoys();
            Amounts();
            BadServer();
            if (args.Length > 2 && args[2].IndexOf("/main/", StringComparison.Ordinal) > 0) ReadMain(args[2]);
            else if (args.Length > 2) Live(args[2]);
        }
        catch (Exception ex) { Console.WriteLine("ERROR " + ex); fails++; }
        Console.WriteLine(fails == 0 ? "RESULT: ALL OK" : "RESULT: " + fails + " FAILED");
        return fails;
    }

    static void Vectors(Dictionary<string, object> v)
    {
        var p = D(v["primitives"]);
        Ok("varint", A(p["varint"]).All(e => Hl.Hex(Hl.Varint(U(A(e)[0]))) == (string)A(e)[1]));
        Ok("hs", A(p["hs"]).All(e => S(Hl.Hs((string)A(e)[0], X(A(e)[1]))) == (string)A(e)[2]));
        Ok("hash_to_point", A(p["hash_to_point"]).All(e => Hl.Hex(Hl.HashToPoint(X(A(e)[0]))) == (string)A(e)[1]));
        Ok("k*G", A(p["gmul"]).All(e => Hl.Hex(Hl.G(Hl.Sc(X(A(e)[0])))) == (string)A(e)[1]));
        Ok("commit", A(p["commit"]).All(e => Hl.Hex(Hl.Commit(Hl.Sc(X(A(e)[0])), U(A(e)[1]))) == (string)A(e)[2]));
        Ok("keys -> address", A(p["keys"]).All(e => new HlKeys(Hl.Sc(X(D(e)["view_secret"])), Hl.Sc(X(D(e)["spend_secret"])), 1).Address == (string)D(e)["address"]));
        Ok("outputs: made with the vector's r", A(p["outputs"]).All(e =>
        {
            var o = D(e); BigInteger mask;
            var m = Hl.MakeOutput((string)o["to"], U(o["amount"]), (int)U(o["index"]), out mask, Hl.Sc(X(o["tx_secret_r"])));
            return Hl.Hex(m.R) == (string)o["R"] && Hl.Hex(m.P) == (string)o["P"] && Hl.Hex(m.C) == (string)o["C"] && Hl.Hex(m.Enc) == (string)o["enc"] && m.Tag == U(o["view_tag"]) && S(mask) == (string)o["mask"];
        }));
        var kk = new HlKeys(BigInteger.Pow(2, 100) + 3, BigInteger.Pow(2, 200) + 5, 1);
        Ok("outputs: scanned", A(p["outputs"]).All(e =>
        {
            var o = D(e);
            var c = Hl.ScanOutput(kk, new HlOut { R = X(o["R"]), P = X(o["P"]), C = X(o["C"]), Enc = X(o["enc"]), Tag = (byte)U(o["view_tag"]) }, (int)U(o["index"]));
            return c != null && c.Amount == U(o["amount"]) && S(c.Mask) == (string)o["mask"] && S(c.X) == (string)o["one_time_secret"];
        }));
        Ok("outputs: a false amount is refused", A(p["outputs"]).All(e =>
        {
            var o = D(e); var enc = X(o["enc"]); enc[0] ^= 1;
            return Hl.ScanOutput(kk, new HlOut { R = X(o["R"]), P = X(o["P"]), C = X(o["C"]), Enc = enc, Tag = (byte)U(o["view_tag"]) }, (int)U(o["index"])) == null;
        }));
        var dp = new HlParams(new Dictionary<string, object> { { "carrier_fee_base", 5000000000L }, { "carrier_fee_bytes", 2048 }, { "carrier_fee_per_kb", 2500000000L } });
        var wf = Path.Combine(Path.GetDirectoryName(vectorsPath), "hl-withdrawal.json");
        if (File.Exists(wf))
        {
            var ws = D(new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(File.ReadAllText(wf)));
            var w4 = new HlParams(D(D(ws["chain4"])["params"]));
            Ok("withdrawal price: only from its height, only for withdrawals, with the size surcharge",
                w4.At(6).CarrierFee(100, true) == 1000 && w4.At(7).CarrierFee(100, true) == 200 && w4.At(7).CarrierFee(100) == 1000 && w4.At(7).CarrierFee(2049, true) == 700);
            Ok("withdrawal price: the higher one until the change is behind", w4.CarrierFeeSoon(5, 100, 30, true) == 1000 && w4.CarrierFeeSoon(6, 100, 30, true) == 200 && w4.CarrierFeeSoon(6, 100) == 1000);
            Ok("withdrawal price: no such parameter, one price", dp.CarrierFee(100, true) == 5000000000UL);
        }
        else Ok("hl-withdrawal.json is next to the vectors", false);
        Ok("carrier_fee", A(p["carrier_fee"]).All(e => dp.CarrierFee((int)U(A(e)[0])) == U(A(e)[1])));
        Ok("round_peg", A(p["round_peg"]).All(e => Hl.RoundPeg(U(A(e)[0])) == U(A(e)[1])) && Hl.RoundPeg(0) == 0 && Hl.RoundPeg(ulong.MaxValue) == 18000000000000000000UL);
        var c3 = new HlParams(D(D(v["chain3"])["params"]));
        Ok("schedule of chain3", c3.At(5).U("max_supply") == 4000000000UL && c3.At(6).U("max_supply") == 10000000000UL,
            c3.At(5).U("max_supply") + " -> " + c3.At(6).U("max_supply"));

        var pr = D(v["proofs"]);
        var cl = D(pr["clsag"]);
        byte[][] rp = A(cl["ringP"]).Select(X).ToArray(), rc = A(cl["ringC"]).Select(X).ToArray();
        byte[] msg = X(cl["msg"]), cp = X(cl["Cp"]);
        var sig = new Hl.Clsag { C0 = X(cl["c0"]), S = Hl.Cat(A(cl["s"]).Select(X).ToArray()), I = X(cl["I"]), D = X(cl["D"]) };
        Ok("CLSAG vector verifies", Hl.ClsagVerify(msg, rp, rc, cp, sig));
        var mine = Hl.ClsagSign(msg, rp, rc, cp, 5, Hl.Sc(X(cl["real_index_secret"])), Hl.Sc(X(cl["z"])));
        Ok("CLSAG signed here: same key image, verifies", Hl.Eq(mine.I, sig.I) && Hl.Eq(mine.D, sig.D) && Hl.ClsagVerify(msg, rp, rc, cp, mine));
        mine.S[3] ^= 1;
        Ok("CLSAG with one changed bit is refused", !Hl.ClsagVerify(msg, rp, rc, cp, mine));
        var b = D(pr["bpp"]);
        byte[][] com = A(b["commitments"]).Select(X).ToArray();
        Ok("BP+ vector verifies", Hl.RangeVerify(com, X(b["proof"])));
        var t = Stopwatch.StartNew();
        var proof = Hl.RangeProve(A(b["values"]).Select(U).ToArray(), A(b["masks"]).Select(m => Hl.Sc(X(m))).ToArray());
        Ok("BP+ proved here verifies (one value 2^64-1)", Hl.RangeVerify(com, proof), t.ElapsedMilliseconds + " ms");
        Ok("BP+ for another commitment is refused", !Hl.RangeVerify(new[] { com[1], com[0] }, proof));
        var sc = D(pr["schnorr"]);
        Ok("Schnorr vector verifies, a wrong message does not", Hl.SchnorrVerify(X(sc["pub"]), X(sc["msg"]), X(sc["sig"])) && !Hl.SchnorrVerify(X(sc["pub"]), X("78"), X(sc["sig"])));
        var x = Hl.Sc(X(sc["secret"]));
        Ok("Schnorr signed here verifies", Hl.SchnorrVerify(Hl.G(x), X(sc["msg"]), Hl.SchnorrSign(x, Hl.G(x), X(sc["msg"]))));

        var words = string.Join(" ", Enumerable.Repeat("abandon", 23)) + " art";
        var seed = Hl.Bip39Seed("  " + words.Replace(" ", "  ") + "\n");
        Ok("BIP39 seed", Hl.Hex(seed) == "408b285c123836004f4b8842c89324c1f01382450c0d439af345ba7fc49acf705489c6fc77dbd4e3dc1dd8cc6bc9f043db8ada1e243c4a0eafb290d399480840");
        var k = HlKeys.FromSeed(seed);
        Ok("keys from the phrase (SPEC 10.1)", S(k.View) == "5f7038859e3d0979def7d7c4eca7aa0a2c6214f650c56a1aadc476de8ce8bc01" && S(k.Spend) == "ed6e2aebab2e39804d78bd52e97e710d3031e5ac1504c0274448c83fd934300d"
            && S(k.Claim) == "3f1873d3dc50832f778d571dd251aa238638902833e0cf302dcec07b7185b409"
            && k.Address == "hl1312cf5310787fd10997341f507358f55c758383a0ccde4b990e7f319db52d554d02b55876551aa53159874f58d5314a16c9329abc1c547b724f9c1503a172675bf6e7226");
        byte[] a1, a2;
        Ok("address: a changed character is refused", Throws(() => Hl.DecodeAddress(k.Address.Substring(0, 50) + (k.Address[50] == '0' ? '1' : '0') + k.Address.Substring(51), out a1, out a2)));
    }

    // Compares ring ages with the reference sampler's shape: an old layer of one output per block.
    static void Decoys()
    {
        var h = Enumerable.Range(1, 200000).Select(i => (long)i).ToList();
        var d = new HlDecoys(h, 200000, 10);
        var ages = new List<double>();
        bool good = true;
        for (int i = 0; i < 1500; i++)
        {
            int real = 1000 + i * 100;
            var r = d.Ring(real, 8);
            good &= r.Length == 8 && r.Contains(real) && r.SequenceEqual(r.OrderBy(q => q)) && r.Distinct().Count() == 8 && r[0] >= 0 && r[7] < h.Count;
            ages.AddRange(r.Where(q => q != real).Select(q => (200000.0 - q) * 120));
        }
        ages.Sort();
        double median = ages[ages.Count / 2] / 3600;
        Ok("rings: 8 different members, sorted, the real one inside", good);
        // median of exp(Gamma(15.53, 1/1.532)) = 5.6 h
        Ok("decoy ages: median near the fitted one", median > 4.6 && median < 6.8, median.ToString("0.0", CultureInfo.InvariantCulture) + " h");
        Ok("a layer of 3 outputs gives a ring of 3", new HlDecoys(new List<long> { 5, 5, 6 }, 20, 2).Ring(1, 8).SequenceEqual(new[] { 0, 1, 2 }));
    }

    // What the amount fields accept (Amount.TryParse): -1 = refused, otherwise atomic units.
    static void Amounts()
    {
        var cases = new Dictionary<string, long> {
            { "1", 100000000 }, { "1.5", 150000000 }, { "1,5", 150000000 }, { "0,125", 12500000 }, { "0.00000001", 1 }, { ".5", 50000000 }, { "5.", 500000000 },
            { "123.456", 12345600000 }, { "1234,567", 123456700000 }, { "1.000", 100000000 },
            { "1,000.50", 100050000000 }, { "1.000,50", 100050000000 }, { "1,000,000", 100000000000000 }, { "1.000.000", 100000000000000 }, { "1 000,5", 100050000000 },
            { "90071992.54740993", 9007199254740993 }, { "92233720368.54775807", long.MaxValue },
            { "1,000", -1 }, { "12,345", -1 }, { "1,2,3", -1 }, { "1.000.5", -1 }, { "1,000.50.2", -1 }, { "1.000,50,2", -1 }, { "1,00.5", -1 },
            { "", -1 }, { ".", -1 }, { "-5", -1 }, { "+5", -1 }, { "1e3", -1 }, { "0x10", -1 }, { "0.000000001", -1 }, { "92233720368.54775808", -1 }, { "\u0661\u0662", -1 } };
        var bad = new List<string>();
        foreach (var culture in new[] { "en-US", "uk-UA", "de-DE", "fa-IR" })
        {
            Thread.CurrentThread.CurrentCulture = new CultureInfo(culture);
            foreach (var c in cases)
            {
                long a; bool ok = Amount.TryParse(c.Key, out a);
                if ((ok ? a : -1) != c.Value) bad.Add(culture + " [" + c.Key + "] -> " + (ok ? a.ToString(CultureInfo.InvariantCulture) : "refused"));
            }
        }
        Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
        Ok("amounts: decimal marks, thousands groups, limits, the same in every locale", bad.Count == 0, string.Join("; ", bad.Take(5)));
        var big = D(new JavaScriptSerializer().DeserializeObject("{\"a\":9007199254740993,\"b\":18446744073709551615,\"c\":9223372036854775807}"));
        Ok("numbers from JSON: exact above 2^53, never a silent zero above 2^63", J.Long(big, "a") == 9007199254740993 && J.Long(big, "b") == long.MaxValue && J.Long(big, "c") == long.MaxValue);
    }

    // A layer node under our control on this computer: what the wallet does when the server is wrong, hacked or reorganized.
    class FakeLayer
    {
        public readonly List<Dictionary<string, object>> Outs = new List<Dictionary<string, object>>();
        public readonly List<string> KeyImages = new List<string>();
        public readonly Dictionary<string, object> Params = new Dictionary<string, object> { { "federation_address", HlWallet.MainFederation }, { "carrier_fee_base", 5000000000L },
            { "carrier_fee_bytes", 2048 }, { "carrier_fee_per_kb", 2500000000L }, { "ring_size", 8 }, { "ring_min_age", 10 }, { "pegout_depth", 10 }, { "max_supply", 1000000000000L }, { "max_pegout", 200000000000L } };
        public long Height = 1000, Supply = 100000000000L, RelayMin = 500000;
        public string RelayAddress = new HlKeys(7, 8, 9).Address, CheckError = null;
        public readonly string Url;
        readonly HttpListener l = new HttpListener();
        public FakeLayer()
        {
            var s = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); s.Start(); int port = ((IPEndPoint)s.LocalEndpoint).Port; s.Stop();
            Url = "http://localhost:" + port;
            l.Prefixes.Add(Url + "/"); l.Start();
            new Thread(() => { try { while (true) Serve(l.GetContext()); } catch { } }) { IsBackground = true }.Start();
        }
        void Serve(HttpListenerContext c)
        {
            var path = c.Request.Url.AbsolutePath; object r;
            lock (this)
            {
                if (path == "/hl/status") r = new { height = Height, outputs = Outs.Count, hidden_supply = Supply };
                else if (path == "/hl/params") r = Params;
                else if (path == "/hl/keyimages") r = new { key_images = KeyImages.ToArray() };
                else if (path == "/hl/outputs") r = new { outputs = Outs.Skip(int.Parse(c.Request.QueryString["from"])).ToArray() };
                else if (path == "/relay/info") r = new Dictionary<string, object> { { "address", RelayAddress }, { "min_fee", RelayMin }, { "per_kb", 100000 }, { "margin_pct", 5 }, { "carrier", Params } };
                else if (path == "/hl/check") r = CheckError == null ? (object)new { ok = true } : new { ok = false, error = CheckError };
                else r = new { carrier = "ab" };
            }
            var b = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(r));
            c.Response.OutputStream.Write(b, 0, b.Length); c.Response.Close();
        }
        public HlOut Pay(string addr, ulong amount, long height, BigInteger? r = null)
        {
            BigInteger mask; var o = Hl.MakeOutput(addr, amount, 0, out mask, r);
            Outs.Add(new Dictionary<string, object> { { "i", Outs.Count }, { "oid", Hl.Hex(Hl.RandomBytes(32)) }, { "R", Hl.Hex(o.R) }, { "P", Hl.Hex(o.P) }, { "C", Hl.Hex(o.C) }, { "enc", Hl.Hex(o.Enc) },
                { "tag", (int)o.Tag }, { "n", 0 }, { "amount", null }, { "height", height } });
            return o;
        }
    }

    static string Key(Action a) { try { a(); return "nothing refused"; } catch (HlException ex) { return ex.Key; } catch (Exception ex) { return ex.GetType().Name + ": " + ex.Message; } }

    static void BadServer()
    {
        const ulong Bcn = Amount.Coin;
        var f = new FakeLayer();
        HlKeys me = HlKeys.FromSeed(Hl.RandomBytes(64)), other = HlKeys.FromSeed(Hl.RandomBytes(64));
        var w = new HlWallet(new HlApi(f.Url), me, true);
        Last = me;
        for (int i = 0; i < 12; i++) f.Pay(other.Address, Bcn, 900 + i);
        f.Pay(me.Address, 300 * Bcn, 920);
        w.Sync();
        Ok("server: own coin found among others'", w.Balance == 300 * Bcn && w.SpendableBalance == 300 * Bcn);
        f.Pay(me.Address, 5 * Bcn, 995); w.Sync();
        Ok("server: a young coin counts, but cannot be spent yet", w.Balance == 305 * Bcn && w.SpendableBalance == 300 * Bcn);
        string k;
        var p = w.PrepareSend(other.Address, 100 * Bcn);
        Ok("server: normal transfer: amount + fees = total", p.Total == p.Amount + p.RelayFee + p.LayerFee && p.RelayFee > 52 * Bcn && p.RelayFee < 53 * Bcn, HlFee(p));
        var o1 = w.PrepareOut(Payee, 100 * Bcn);
        Ok("withdrawal: a layer with one price: about 52.5", o1.RelayFee > 52 * Bcn && o1.RelayFee < 53 * Bcn, HlFee(o1));
        lock (f) f.Params["carrier_fee_pegout"] = 1000000000L;
        o1 = w.PrepareOut(Payee, 100 * Bcn); p = w.PrepareSend(other.Address, 100 * Bcn);
        Ok("withdrawal at the lower price: about 10.5, a transfer still 52.5", o1.RelayFee > 10 * Bcn && o1.RelayFee < 11 * Bcn && p.RelayFee > 52 * Bcn, HlFee(o1) + " / " + HlFee(p));
        Quotes(f);
        k = Key(() => w.PrepareOut(Payee.Substring(0, 97) + "X", 100 * Bcn)); Ok("withdrawal to an address with a typo refused", k == "s.bad_addr", k);
        lock (f) f.Params.Remove("carrier_fee_pegout");
        var d = w.PrepareIn(1234 * Bcn, "");
        Ok("deposit: rounded to 2 digits, record inside the extra field, fee 50 BCN", d.Amount == 1200 * Bcn && d.Extra.StartsWith("48") && d.Extra.EndsWith(d.RecordHex) && d.CarrierFee == 50 * Bcn);
        var q = w.PrepareIn(1234 * Bcn, other.Address);
        Ok("deposit to somebody keeps the exact amount", q.Amount == 1234 * Bcn && q.PayOther);
        f.Params["federation_address"] = "bcnZotherAddressOfAThief"; var w2 = new HlWallet(new HlApi(f.Url), me, true);
        k = Key(() => w2.PrepareIn(100 * Bcn, "")); Ok("server names another federation address: deposit refused", k == "hl.fed_changed", k);
        f.Params["federation_address"] = HlWallet.MainFederation;
        k = Key(() => w.PrepareOut(HlWallet.MainFederation, 10 * Bcn)); Ok("withdrawal to the federation's own address refused", k == "hl.fed_address", k);
        f.RelayMin = 1000L * (long)Bcn; k = Key(() => w.PrepareSend(other.Address, Bcn)); Ok("relay asks 1000 BCN: refused", k == "hl.fee_high", k); f.RelayMin = 500000;
        f.Params["carrier_fee_base"] = 600L * (long)Bcn; var w3 = new HlWallet(new HlApi(f.Url), me, true);
        k = Key(() => w3.PrepareIn(1000 * Bcn, "")); Ok("server asks a 600 BCN miner fee for a deposit: refused", k == "hl.fee_high", k); f.Params["carrier_fee_base"] = 5000000000L;
        f.Params["pegin_fee"] = 600L * (long)Bcn; var w5 = new HlWallet(new HlApi(f.Url), me, true);
        k = Key(() => w5.PrepareIn(1000 * Bcn, "")); Ok("server asks a 600 BCN layer fee for a deposit: refused", k == "hl.fee_high", k); f.Params.Remove("pegin_fee");
        f.Params.Remove("max_supply"); var w6 = new HlWallet(new HlApi(f.Url), me, true);
        k = Key(() => w6.PrepareIn(1000 * Bcn, "")); Ok("main layer without a deposit limit: deposit refused", k.Contains("max_supply"), k);
        Ok("test layer without a deposit limit: deposit allowed", Key(() => new HlWallet(new HlApi(f.Url), me, false).PrepareIn(1000 * Bcn, "")) == "nothing refused");
        f.Params["max_supply"] = 1000000000000L;
        k = Key(() => w.PrepareIn(9500 * Bcn, "")); Ok("deposit above the layer's room refused", k == "hl.layer_full", k);
        var late = w.PrepareIn(1000 * Bcn, "");
        Ok("deposit: nothing changed before sending, goes on", Key(() => w.RecheckIn(late)) == "nothing refused");
        lock (f) f.Supply = 9500L * (long)Bcn;
        k = Key(() => w.RecheckIn(late)); Ok("deposit: the layer filled up while the user was confirming: stopped", k == "hl.layer_full", k);
        lock (f) f.Supply = 100000000000L; w.Sync();
        k = Key(() => w.PrepareOut(Payee, 2500 * Bcn)); Ok("withdrawal above the limit refused", k == "hl.pegout_limit", k);
        f.CheckError = "ring member too young"; k = Key(() => w.PrepareSend(other.Address, Bcn)); Ok("the layer's node would refuse: shown before sending", k == "hl.refused", k); f.CheckError = null;
        p = w.PrepareSend(other.Address, 100 * Bcn); w.Submit(p); w.Sync();
        Ok("after sending, the coin is set aside, also after a sync", w.SpendableBalance == 0 && w.Balance == 5 * Bcn);
        k = Key(() => w.PrepareSend(other.Address, Bcn)); Ok("a second transfer cannot use the same coin", k == "hl.no_funds", k);
        f.KeyImages.Add(Hl.Hex(p.Coins[0].KeyImage)); w.Sync();
        Ok("the coin is shown as spent once the layer has it", w.Coins().Single(c => c.Amount == 300 * Bcn).Spent);
        // the last outputs replaced by others at the same length: a reorganization the count does not show
        lock (f) { f.Outs.RemoveAt(f.Outs.Count - 1); f.Pay(me.Address, 7 * Bcn, 995); } w.Sync();
        Ok("reorganization with the same number of outputs is noticed", w.Balance == 7 * Bcn, w.Balance.ToString());
        // the same one-time key twice ("burning"): only one of the two can ever be spent
        f.Pay(me.Address, 40 * Bcn, 996, 12345); f.Pay(me.Address, 60 * Bcn, 996, 12345); w.Sync();
        Ok("two outputs with one key image count once", w.Balance == 67 * Bcn, w.Balance.ToString());
        lock (f) { f.Pay(me.Address, 9 * Bcn, 997); var enc = Hl.Unhex((string)f.Outs.Last()["enc"]); enc[6] ^= 0x40; f.Outs.Last()["enc"] = Hl.Hex(enc); } w.Sync();
        Ok("a coin with a false amount is ignored", w.Balance == 67 * Bcn);
        lock (f) f.Outs.Last()["i"] = 5000; var w4 = new HlWallet(new HlApi(f.Url), me, true);
        Ok("an output list out of order is an error, not a wrong balance", Throws(() => w4.Sync()));
    }
    // the price shown while typing = the price of the transaction built afterwards
    const string Payee = "bcnZPvNYRDSeidbRJM5jfc14dbuP1ptNkPNURxGPKeNKAGb393XUif3Uv1kxXr69mVjenDvhczcDuJCMfvok1yxv2zFY2PkK8W";      // a well-formed address

    static void Quotes(FakeLayer f)
    {
        const ulong Bcn = Amount.Coin;
        HlKeys me = HlKeys.FromSeed(Hl.RandomBytes(64)), other = HlKeys.FromSeed(Hl.RandomBytes(64));
        int before; lock (f) before = f.Outs.Count;
        var coins = new ulong[] { 100, 60, 50, 40, 30, 20, 10, 10, 5 };
        lock (f) { f.Outs.RemoveRange(13, before - 13); foreach (var c in coins) f.Pay(me.Address, c * Bcn, 940); }
        var w = new HlWallet(new HlApi(f.Url), me, true);
        w.Sync(); w.FetchRelay();
        var own = w.Coins().Select(c => c.Amount).ToList();
        foreach (bool wd in new[] { true, false })
        {
            string bad = ""; int extra = 0, n = 0;
            foreach (ulong a in new ulong[] { 1, 20, 45, 80, 99, 130, 150, 180, 200, 210, 240, 270 })
            {
                var q = w.Quote(own, a * Bcn, wd); HlPrepared p = null; string k = Key(() => p = wd ? w.PrepareOut(Payee, a * Bcn) : w.PrepareSend(other.Address, a * Bcn));
                n++;
                if (q.Enough != (p != null)) bad += " " + a + ": enough=" + q.Enough + " but " + k;
                else if (p != null && (q.Total != p.Total || q.Coins != p.Coins.Count || q.RelayFee + q.Extra != p.RelayFee)) bad += " " + a + ": " + q.Total + "/" + q.Coins + " but " + p.Total + "/" + p.Coins.Count;
                if (q.Enough && q.Extra > 0) extra++;
            }
            Ok("quote = built " + (wd ? "withdrawal" : "transfer") + ", " + n + " amounts, " + extra + " with a surcharge", bad == "" && extra > 0, bad);
            var e = w.Quote(own, 0, wd);
            HlPrepared m = null, s = null; string k1 = Key(() => m = wd ? w.PrepareOut(Payee, e.Max) : w.PrepareSend(other.Address, e.Max)), k2 = Key(() => s = wd ? w.PrepareOut(Payee, e.NoExtra) : w.PrepareSend(other.Address, e.NoExtra));
            Ok("quote: the largest amount and the largest without a surcharge can be built", m != null && s != null && s.RelayFee == e.RelayFee && e.NoExtra < e.Max, k1 + " " + k2 + " max " + Amount.Format((long)e.Max) + ", no surcharge " + Amount.Format((long)e.NoExtra));
            Ok("quote: more than the largest amount is refused", !w.Quote(own, wd ? e.Max / 10 * 11 : e.Max + 1, wd).Enough);
        }
        lock (f) f.Outs.RemoveRange(13, f.Outs.Count - 13);
        lock (f) f.Pay(Last.Address, 5 * Bcn, 995);
    }
    static HlKeys Last;
    static string HlFee(HlPrepared p) { return Amount.Format((long)p.RelayFee); }

    static void Wait(string what, HlWallet w, Func<bool> done, int minutes)
    {
        var until = DateTime.UtcNow.AddMinutes(minutes);
        while (DateTime.UtcNow < until) { try { w.Sync(); if (done()) { Ok(what, true); return; } } catch (Exception ex) { Console.WriteLine("  retry: " + ex.Message); } Thread.Sleep(15000); }
        Ok(what, false);
    }

    // The main network, reading only: random keys, nothing is built or sent.
    static void ReadMain(string url)
    {
        var w = new HlWallet(new HlApi(url), HlKeys.FromSeed(Hl.RandomBytes(64)), true);
        var t = Stopwatch.StartNew(); w.Sync(); long ms = t.ElapsedMilliseconds;
        Ok("main: the layer is scanned, nothing of ours in it", w.Top > 3679897 && w.Balance == 0, "block " + w.Top + ", " + ms + " ms");
        Ok("main: the federation address is the pinned one", w.Params.FederationAddress == HlWallet.MainFederation);
        t.Restart(); w.Sync();
        Ok("main: a second sync finds no change", w.Balance == 0, t.ElapsedMilliseconds + " ms");
    }

    static void Live(string url)
    {
        if (url.IndexOf("/test/", StringComparison.Ordinal) < 0 && url.IndexOf("127.0.0.1", StringComparison.Ordinal) < 0) throw new Exception("test network only");
        var api = new HlApi(url);
        HlWallet a = new HlWallet(api, HlKeys.FromSeed(Hl.RandomBytes(64)), false), b = new HlWallet(api, HlKeys.FromSeed(Hl.RandomBytes(64)), false);
        var t = Stopwatch.StartNew();
        a.Sync();
        Ok("live: the layer is scanned", a.Top > 0 && a.Balance == 0, "block " + a.Top + ", " + t.ElapsedMilliseconds + " ms");
        var f = api.Post("/faucet", new Dictionary<string, object> { { "address", a.Address } });
        ulong got = U(f["amount"]);
        Wait("live: faucet coins arrived and can be spent", a, () => a.SpendableBalance == got, 25);
        var deny = new HlException("");
        try { a.PrepareSend(b.Address, got); } catch (HlException ex) { deny = ex; }
        Ok("live: more than the balance is refused", deny.Key == "hl.no_funds");
        try { a.PrepareSend(new HlRelay(api.Get("/relay/info")).Address, 1); } catch (HlException ex) { deny = ex; }
        Ok("live: the relay is not a recipient", deny.Key == "hl.relay_address");
        t.Restart();
        var p = a.PrepareSend(b.Address, 20 * Amount.Coin + 123);
        Ok("live: transfer built, the layer's node would accept it", p.Raw.Length > 0, t.ElapsedMilliseconds + " ms, " + p.Bytes + " bytes, fees " + Amount.Format((long)(p.RelayFee + p.LayerFee)));
        a.Submit(p);
        Ok("live: the used coin is set aside", a.SpendableBalance == 0);
        Wait("live: the recipient has the exact amount", b, () => b.Balance == 20 * Amount.Coin + 123, 25);
        Wait("live: the sender has the exact change", a, () => a.Balance == (decimal)got - p.Total && a.SpendableBalance == a.Balance, 25);
    }
}
