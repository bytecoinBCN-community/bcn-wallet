using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace BcnWallet
{
    // Hidden amounts: the wallet side of the BCN hidden layer (protocol HTX v4, SPEC.md of the layer), a C# port of the
    // reference wallet. Curve arithmetic, hash-to-point, CLSAG and the Bulletproofs+ prover are the layer's own C code
    // in hlnative.dll; this file holds everything else: hashes, scalars, addresses, outputs, the transaction format,
    // decoys and coin selection. Checked against the layer's test vectors by tools\test-hidden.ps1.
    // Not audited, not constant-time.
    public static class HlNative
    {
        public const string FileName = "hlnative.dll";
        // tools\hlnative\build-win.sh gives the same bytes; a different file is not loaded
        public const string Sha256 = "3aff53253e90ac79f872cb8d020ff2cce8e1cbdaf46ab445a2ce47bb1623cbf2";

        const CallingConvention C = CallingConvention.Cdecl;
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryEx(string file, IntPtr zero, uint flags);
        [DllImport(FileName, CallingConvention = C)] public static extern int hl_decode(byte[] o, byte[] b, int checkSubgroup);
        [DllImport(FileName, CallingConvention = C)] public static extern int hl_add(byte[] o, byte[] a, byte[] b);
        [DllImport(FileName, CallingConvention = C)] public static extern int hl_sub(byte[] o, byte[] a, byte[] b);
        [DllImport(FileName, CallingConvention = C)] public static extern int hl_mul(byte[] o, byte[] s, byte[] a);
        [DllImport(FileName, CallingConvention = C)] public static extern int hl_basemul(byte[] o, byte[] s);
        [DllImport(FileName, CallingConvention = C)] public static extern int hl_h2p(byte[] o, byte[] data, int n);
        [DllImport(FileName, CallingConvention = C)] public static extern int hl_sha512(byte[] o, byte[] data, int n);
        [DllImport(FileName, CallingConvention = C)] public static extern int hl_view_tags(int n, byte[] a, byte[] rs, byte[] idx, byte[] shared, byte[] tags, byte[] ok);
        [DllImport(FileName, CallingConvention = C)] public static extern int hl_clsag_sign(byte[] msg, int msgLen, int n, byte[] ringP, byte[] ringC, byte[] cp, int l,
            byte[] p, byte[] z, byte[] rnd, byte[] c0, byte[] s, byte[] i, byte[] d);
        [DllImport(FileName, CallingConvention = C)] public static extern int hl_clsag_verify(byte[] msg, int msgLen, int n, byte[] ringP, byte[] ringC, byte[] cp,
            byte[] c0, byte[] s, byte[] i, byte[] d);
        [DllImport(FileName, CallingConvention = C)] public static extern int hl_bpp_prove(int m, ulong[] values, byte[] masks, byte[] rnd, byte[] proof);
        [DllImport(FileName, CallingConvention = C)] public static extern int hl_bpp_verify(int m, byte[] commitments, byte[] proof, int len);

        static readonly object gate = new object();
        static bool loaded;

        public static string DllPath { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, FileName); } }

        // Loads the library by its full path, and only when its SHA-256 is the pinned one (the file stays open and
        // write-locked between the check and the load). Later DllImport calls bind to this loaded module.
        public static void Load(string path = null)
        {
            lock (gate)
            {
                if (loaded) return;
                path = path ?? DllPath;
                if (IntPtr.Size != 8) throw new Exception(L.T("hl.need_x64"));
                if (!File.Exists(path)) throw new Exception(L.F("hl.dll_missing", FileName));
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var sha = SHA256.Create())
                {
                    if (Hl.Hex(sha.ComputeHash(f)) != Sha256) throw new Exception(L.F("hl.dll_bad", FileName));
                    if (LoadLibraryEx(path, IntPtr.Zero, 0x100 | 0x800) == IntPtr.Zero) throw new Exception(L.F("hl.dll_missing", FileName) + " (" + Marshal.GetLastWin32Error() + ")");
                }
                loaded = true;
            }
        }
    }

    // A failure the page explains in the user's language: Key is a text of the lang files, Args its amounts.
    public class HlException : Exception
    {
        public readonly string Key;
        public readonly object[] Args;
        public HlException(string key, params object[] args) : base(key) { Key = key; Args = args; }
    }

    // Bytes, hashes, scalars, points, outputs (SPEC sections 2, 3, 5)
    public static class Hl
    {
        public static readonly BigInteger Order = BigInteger.Pow(2, 252) + BigInteger.Parse("27742317777372353535851937790883648493", CultureInfo.InvariantCulture);
        static readonly byte[] H = Unhex("8b655970153799af2aeadc9ff1add0ea6c7251d54154cfa92c173a0dd39c1f94");
        static readonly RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider();

        // ---- bytes
        public static string Hex(byte[] b)
        {
            var sb = new StringBuilder(b.Length * 2);
            foreach (var x in b) sb.Append(x.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
        public static byte[] Unhex(string s)
        {
            if (s == null || s.Length % 2 != 0) throw new FormatException("bad hex");
            var b = new byte[s.Length / 2];
            for (int i = 0; i < b.Length; i++) b[i] = (byte)(Nibble(s[2 * i]) << 4 | Nibble(s[2 * i + 1]));
            return b;
        }
        static int Nibble(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            throw new FormatException("bad hex");
        }
        public static byte[] Cat(params byte[][] parts)
        {
            var o = new byte[parts.Sum(p => p.Length)];
            int n = 0;
            foreach (var p in parts) { Buffer.BlockCopy(p, 0, o, n, p.Length); n += p.Length; }
            return o;
        }
        public static byte[] Sub(byte[] a, int from, int len) { var o = new byte[len]; Buffer.BlockCopy(a, from, o, 0, len); return o; }
        public static bool Eq(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }
        public static byte[] Le32(int n) { return new[] { (byte)n, (byte)(n >> 8), (byte)(n >> 16), (byte)(n >> 24) }; }
        public static byte[] Le64(ulong v) { var b = new byte[8]; for (int i = 0; i < 8; i++) { b[i] = (byte)v; v >>= 8; } return b; }
        public static ulong FromLe64(byte[] b) { ulong v = 0; for (int i = 7; i >= 0; i--) v = v << 8 | b[i]; return v; }
        public static byte[] Utf8(string s) { return Encoding.UTF8.GetBytes(s); }
        public static byte[] Varint(ulong n)
        {
            var o = new List<byte>();
            for (;;)
            {
                byte b = (byte)(n & 0x7f);
                n >>= 7;
                if (n != 0) o.Add((byte)(b | 0x80)); else { o.Add(b); return o.ToArray(); }
            }
        }

        // ---- hashes
        public static byte[] Sha512(byte[] m) { var o = new byte[64]; if (HlNative.hl_sha512(o, m, m.Length) != 0) throw new Exception("sha512"); return o; }
        public static byte[] Sha256(byte[] m) { using (var h = SHA256.Create()) return h.ComputeHash(m); }

        // ---- scalars
        public static BigInteger Int(byte[] le) { var b = new byte[le.Length + 1]; Buffer.BlockCopy(le, 0, b, 0, le.Length); return new BigInteger(b); }
        public static BigInteger Mod(BigInteger a) { a = BigInteger.Remainder(a, Order); return a.Sign < 0 ? a + Order : a; }
        public static BigInteger Sc(byte[] b) { return Mod(Int(b)); }
        public static byte[] ScBytes(BigInteger k)
        {
            var t = Mod(k).ToByteArray();
            var o = new byte[32];
            Buffer.BlockCopy(t, 0, o, 0, Math.Min(32, t.Length));
            return o;
        }
        public static byte[] RandomBytes(int n) { var b = new byte[n]; rng.GetBytes(b); return b; }
        public static BigInteger RandomScalar() { return BigInteger.Remainder(Int(RandomBytes(64)), Order - 1) + 1; }
        public static BigInteger Hs(string domain, params byte[][] parts)
        {
            var c = new List<byte[]> { Utf8("BCN-HL1/" + domain), new byte[1] };
            foreach (var p in parts) { c.Add(Le32(p.Length)); c.Add(p); }
            return Mod(Int(Sha512(Cat(c.ToArray()))));
        }

        // ---- points: canonical 32-byte encodings
        public static byte[] Decode(byte[] b, bool checkSubgroup = true)
        {
            if (b == null || b.Length != 32) throw new FormatException("bad point length");
            var o = new byte[32];
            int rc = HlNative.hl_decode(o, b, checkSubgroup ? 1 : 0);
            if (rc != 0) throw new FormatException(rc == -1 ? "not a curve point" : "point not in the prime-order subgroup");
            return o;
        }
        static byte[] Ok(int rc, byte[] o) { if (rc != 0) throw new FormatException("not a curve point"); return o; }
        public static byte[] Add(byte[] a, byte[] b) { var o = new byte[32]; return Ok(HlNative.hl_add(o, a, b), o); }
        public static byte[] SubP(byte[] a, byte[] b) { var o = new byte[32]; return Ok(HlNative.hl_sub(o, a, b), o); }
        public static byte[] Mul(BigInteger k, byte[] p) { var o = new byte[32]; return Ok(HlNative.hl_mul(o, ScBytes(k), p), o); }
        public static byte[] G(BigInteger k) { var o = new byte[32]; return Ok(HlNative.hl_basemul(o, ScBytes(k)), o); }
        public static byte[] Commit(BigInteger y, ulong v) { return Add(G(y), Mul(new BigInteger(v), H)); }
        public static byte[] HashToPoint(byte[] d) { var o = new byte[32]; return Ok(HlNative.hl_h2p(o, d, d.Length), o); }
        public static byte[] KeyImage(BigInteger x, byte[] p) { return Mul(x, HashToPoint(p)); }

        // ---- proofs
        public static byte[] SchnorrSign(BigInteger x, byte[] pub, byte[] msg)
        {
            var k = RandomScalar();
            var e = Hs("sig", G(k), pub, msg);
            return Cat(ScBytes(e), ScBytes(k + e * x));
        }
        public static bool SchnorrVerify(byte[] pub, byte[] msg, byte[] sig)
        {
            if (sig.Length != 64) return false;
            BigInteger e = Sc(Sub(sig, 0, 32)), s = Sc(Sub(sig, 32, 32));
            return Hs("sig", SubP(G(s), Mul(e, pub)), pub, msg) == e;
        }

        public class Clsag { public byte[] C0, S, I, D; }   // S: n scalars of 32 bytes
        public static Clsag ClsagSign(byte[] msg, byte[][] ringP, byte[][] ringC, byte[] cp, int l, BigInteger p, BigInteger z)
        {
            int n = ringP.Length;
            var rnd = Cat(Enumerable.Range(0, n).Select(_ => ScBytes(RandomScalar())).ToArray());
            var r = new Clsag { C0 = new byte[32], S = new byte[32 * n], I = new byte[32], D = new byte[32] };
            if (HlNative.hl_clsag_sign(msg, msg.Length, n, Cat(ringP), Cat(ringC), cp, l, ScBytes(p), ScBytes(z), rnd, r.C0, r.S, r.I, r.D) != 0)
                throw new Exception("clsag_sign failed");
            return r;
        }
        public static bool ClsagVerify(byte[] msg, byte[][] ringP, byte[][] ringC, byte[] cp, Clsag s)
        {
            return HlNative.hl_clsag_verify(msg, msg.Length, ringP.Length, Cat(ringP), Cat(ringC), cp, s.C0, s.S, s.I, s.D) == 1;
        }

        static int Log2N(int m) { int p = 1; while (p < m) p *= 2; int n = p * 64, r = 0; while (1 << r < n) r++; return r; }
        public static int ProofSize(int m) { return 32 + 64 * Log2N(m) + 64 + 96; }
        public static byte[] RangeProve(ulong[] values, BigInteger[] masks)
        {
            int m = values.Length;
            if (m < 1 || m > 16 || masks.Length != m) throw new Exception("bad number of outputs");
            var rnd = Cat(Enumerable.Range(0, 1 + 2 * Log2N(m) + 4).Select(_ => ScBytes(RandomScalar())).ToArray());
            var proof = new byte[ProofSize(m)];
            if (HlNative.hl_bpp_prove(m, values, Cat(masks.Select(x => ScBytes(x)).ToArray()), rnd, proof) != 0) throw new Exception("range proof failed");
            return proof;
        }
        public static bool RangeVerify(byte[][] commitments, byte[] proof)
        {
            return HlNative.hl_bpp_verify(commitments.Length, Cat(commitments), proof, proof.Length) == 1;
        }

        // ---- addresses
        public static bool LooksLikeAddress(string a)
        {
            if (a == null || a.Length != 139 || !a.StartsWith("hl1", StringComparison.Ordinal)) return false;
            for (int i = 3; i < a.Length; i++) if (!(a[i] >= '0' && a[i] <= '9' || a[i] >= 'a' && a[i] <= 'f')) return false;
            return true;
        }
        public static string EncodeAddress(byte[] v, byte[] s) { var body = Cat(v, s); return "hl1" + Hex(Cat(body, Sub(Sha256(body), 0, 4))); }
        public static void DecodeAddress(string a, out byte[] v, out byte[] s)
        {
            if (!LooksLikeAddress(a)) throw new HlException("hl.bad_address");
            var raw = Unhex(a.Substring(3));
            var body = Sub(raw, 0, 64);
            if (!Eq(Sub(Sha256(body), 0, 4), Sub(raw, 64, 4))) throw new HlException("hl.bad_checksum");
            try { v = Decode(Sub(body, 0, 32)); s = Decode(Sub(body, 32, 32)); }
            catch (FormatException) { throw new HlException("hl.bad_checksum"); }
        }

        // ---- outputs
        static byte[] Tagged(string label, byte[] shared, int index) { return Sha512(Cat(Utf8("BCN-HL1/" + label), shared, Le32(index))); }
        public static byte ViewTag(byte[] shared, int index) { return Tagged("viewtag", shared, index)[0]; }
        static byte[] XorPad(byte[] a, byte[] shared, int index)
        {
            var p = Tagged("amount", shared, index);
            var o = new byte[8];
            for (int i = 0; i < 8; i++) o[i] = (byte)(a[i] ^ p[i]);
            return o;
        }

        public static HlOut MakeOutput(string addr, ulong amount, int index, out BigInteger mask, BigInteger? fixedR = null)
        {
            byte[] v, s;
            DecodeAddress(addr, out v, out s);
            var r = fixedR ?? RandomScalar();
            var shared = Mul(r, v);
            var i4 = Le32(index);
            mask = Hs("mask", shared, i4);
            return new HlOut { R = G(r), P = Add(G(Hs("derive", shared, i4)), s), C = Commit(mask, amount), Enc = XorPad(Le64(amount), shared, index), Tag = ViewTag(shared, index) };
        }

        // null: not ours, or the sender lied about the amount (then it cannot be spent)
        public static HlCoin ScanOutput(HlKeys k, HlOut o, int index, byte[] shared = null)
        {
            shared = shared ?? Mul(k.View, o.R);
            if (ViewTag(shared, index) != o.Tag) return null;
            var i4 = Le32(index);
            var d = Hs("derive", shared, i4);
            if (!Eq(Add(G(d), k.S), o.P)) return null;
            var amount = FromLe64(XorPad(o.Enc, shared, index));
            var mask = Hs("mask", shared, i4);
            if (!Eq(Commit(mask, amount), o.C)) return null;
            return new HlCoin { Amount = amount, Mask = mask, X = Mod(d + k.Spend) };
        }

        // The standard BIP39 seed (SPEC 10.1): PBKDF2-HMAC-SHA512(NFKD phrase, "mnemonic", 2048), 64 bytes. The hidden
        // keys come from the phrase alone, so any wallet with the same 24 words finds the same hidden coins.
        public static byte[] Bip39Seed(string mnemonic)
        {
            var words = string.Join(" ", mnemonic.Split((char[])null, StringSplitOptions.RemoveEmptyEntries)).Normalize(NormalizationForm.FormKD);
            var pw = Utf8(words);
            try { using (var kdf = new Rfc2898DeriveBytes(pw, Utf8("mnemonic"), 2048, HashAlgorithmName.SHA512)) return kdf.GetBytes(64); }
            finally { Array.Clear(pw, 0, pw.Length); }
        }

        // Peg amounts are public: rounded down to 2 significant digits they do not link a deposit to a later withdrawal.
        public static ulong RoundPeg(ulong a)
        {
            ulong step = 1;
            for (ulong t = a; t >= 100; t /= 10) step *= 10;
            return a / step * step;
        }
    }

    public class HlOut { public byte[] R, P, C, Enc; public byte Tag; }

    public class HlCoin
    {
        public ulong Amount;
        public BigInteger Mask, X;
        public int Index;           // global output index
        public long Height;
        public byte[] P, C, KeyImage;
        public string Kind = "hidden";
        public bool Spent;
        public DateTime Reserved = DateTime.MinValue;   // used in a transaction handed to the relay, not in the layer yet
    }

    public class HlKeys
    {
        public readonly BigInteger View, Spend, Claim;
        public readonly byte[] V, S, ClaimPub;
        public HlKeys(BigInteger view, BigInteger spend, BigInteger claim)
        {
            View = Hl.Mod(view); Spend = Hl.Mod(spend); Claim = Hl.Mod(claim);
            V = Hl.G(View); S = Hl.G(Spend); ClaimPub = Hl.G(Claim);
        }
        public string Address { get { return Hl.EncodeAddress(V, S); } }
        public static HlKeys FromSeed(byte[] seed, int account = 0)
        {
            if (seed.Length < 32) throw new Exception("seed shorter than 32 bytes");
            var acc = Hl.Le32(account);
            BigInteger a = Hl.Hs("keys/view", seed, acc), s = Hl.Hs("keys/spend", seed, acc), c = Hl.Hs("keys/claim", seed, acc);
            if (a.IsZero || s.IsZero || c.IsZero) throw new Exception("degenerate seed");
            return new HlKeys(a, s, c);
        }
    }

    // A hidden transaction, HTX v4 (SPEC section 4)
    public class HlTx
    {
        public class Input { public int[] Ring; public byte[] Cp, I; public Hl.Clsag Sig; }
        public readonly List<Input> Inputs = new List<Input>();
        public readonly List<HlOut> Outputs = new List<HlOut>();
        public ulong Fee, Pegin, Pegout, RefCount;
        public string PegoutAddress = "";
        public byte[] RangeProof = new byte[0], KernelSig = new byte[0];

        byte[] Body()
        {
            var pa = Hl.Utf8(PegoutAddress);
            var b = new List<byte[]> { new byte[] { 4 }, Hl.Varint(Fee), Hl.Varint(Pegin), Hl.Varint(Pegout), Hl.Varint(RefCount), Hl.Varint((ulong)pa.Length), pa, Hl.Varint((ulong)Inputs.Count) };
            foreach (var i in Inputs)
            {
                b.Add(Hl.Varint((ulong)i.Ring.Length));
                int prev = 0;
                foreach (var idx in i.Ring) { b.Add(Hl.Varint((ulong)(idx - prev))); prev = idx; }
                b.Add(i.Cp); b.Add(i.I);
            }
            b.Add(Hl.Varint((ulong)Outputs.Count));
            foreach (var o in Outputs) { b.Add(o.R); b.Add(o.P); b.Add(o.C); b.Add(o.Enc); b.Add(new[] { o.Tag }); }
            return Hl.Cat(b.ToArray());
        }
        // the records that carrier_fee_pegout applies to (SPEC 7.1)
        public bool IsWithdrawal { get { return Pegout > 0 && Pegin == 0 && Outputs.Count <= 2; } }
        // Bytes of a record with these counts, without building it (the ring's indices take a few bytes more or less).
        public static int SizeOf(int inputs, int outputs, int ringSize, int layerOutputs, ulong pegout)
        {
            var t = new HlTx { Fee = Amount.Coin / 50, Pegout = pegout, PegoutAddress = pegout > 0 ? new string('b', 98) : "", RefCount = (ulong)layerOutputs, KernelSig = new byte[64] };
            int n = Math.Max(1, Math.Min(ringSize, layerOutputs));
            var z = new byte[32];
            for (int i = 0; i < inputs; i++)
                t.Inputs.Add(new Input { Ring = Enumerable.Range(1, n).Select(k => (int)((long)layerOutputs * k / (n + 1))).ToArray(), Cp = z, I = z, Sig = new Hl.Clsag { C0 = z, S = new byte[32 * n], D = z } });
            for (int i = 0; i < outputs; i++) t.Outputs.Add(new HlOut { R = z, P = z, C = z, Enc = new byte[8] });
            t.RangeProof = new byte[Hl.ProofSize(outputs)];
            return t.Serialize().Length;
        }
        public byte[] Digest() { return Hl.Sha256(Hl.Cat(Hl.Utf8("BCN-HL1/tx"), Body())); }
        public byte[] Serialize()
        {
            var b = new List<byte[]> { Body() };
            foreach (var i in Inputs) { b.Add(i.Sig.C0); b.Add(i.Sig.S); b.Add(i.Sig.D); }
            b.Add(Hl.Varint((ulong)RangeProof.Length)); b.Add(RangeProof); b.Add(KernelSig);
            return Hl.Cat(b.ToArray());
        }
        // what goes into the extra field of the BCN transaction that carries the record
        public byte[] ToExtra() { var p = Serialize(); return Hl.Cat(new byte[] { 0x48 }, Hl.Varint((ulong)p.Length), p); }
    }

    // The layer's parameters (params.json): amounts in atomic units, with the scheduled changes applied by At().
    public class HlParams
    {
        static readonly string[] Scheduled = { "carrier_fee_base", "carrier_fee_bytes", "carrier_fee_per_kb", "max_records_per_block", "min_fee",
            "fee_per_output", "pegin_fee", "miner_share_pct", "max_supply", "max_pegout", "carrier_fee_pegout" };
        readonly Dictionary<string, object> d;
        public HlParams(Dictionary<string, object> raw) { d = raw; }
        public ulong U(string k) { object v; return d.TryGetValue(k, out v) && v != null ? Convert.ToUInt64(v, CultureInfo.InvariantCulture) : 0; }
        public string FederationAddress { get { return J.Str(d, "federation_address"); } }
        public int RingSize { get { return (int)U("ring_size"); } }
        public int RingMinAge { get { return (int)U("ring_min_age"); } }
        public int PegoutDepth { get { return (int)U("pegout_depth"); } }
        IEnumerable<Dictionary<string, object>> Schedule { get { return J.Arr(d, "schedule").OrderBy(e => J.Long(e, "from_height")); } }   // OrderBy is stable: later entries win
        public HlParams At(long height)
        {
            var p = new Dictionary<string, object>(d);
            foreach (var e in Schedule) if (height >= J.Long(e, "from_height")) foreach (var k in Scheduled) if (e.ContainsKey(k)) p[k] = e[k];
            return new HlParams(p);
        }
        // withdrawal: HlTx.IsWithdrawal; a layer without carrier_fee_pegout has one price for every record
        public ulong CarrierFee(int bytes, bool withdrawal = false)
        {
            ulong more = (ulong)Math.Max(0, bytes - (int)U("carrier_fee_bytes"));
            object v;
            bool own = withdrawal && d.TryGetValue("carrier_fee_pegout", out v) && v != null;
            return U(own ? "carrier_fee_pegout" : "carrier_fee_base") + U("carrier_fee_per_kb") * ((more + 1023) / 1024);
        }
        // enough for every rule in force in the next blocks (a transaction may wait to be mined)
        public ulong CarrierFeeSoon(long height, int bytes, int blocks = 30, bool withdrawal = false)
        {
            ulong best = At(height + 1).CarrierFee(bytes, withdrawal);
            foreach (var e in Schedule)
            {
                long h = J.Long(e, "from_height");
                if (h > height + 1 && h <= height + blocks) best = Math.Max(best, At(h).CarrierFee(bytes, withdrawal));
            }
            return best;
        }
    }

    public class HlRelay
    {
        public string Address;
        ulong minFee, perKb, marginPct;
        HlParams carrier;
        public HlRelay(Dictionary<string, object> d)
        {
            var p = new HlParams(d);
            Address = J.Str(d, "address"); minFee = p.U("min_fee"); perKb = p.U("per_kb"); marginPct = p.U("margin_pct");
            carrier = new HlParams(J.Obj(d, "carrier") ?? new Dictionary<string, object>());
        }
        // the relay's margin + the BCN fee its carrier must pay
        public ulong Price(int size, bool withdrawal = false)
        {
            ulong c = carrier.CarrierFee(size, withdrawal);
            return minFee + perKb * (ulong)((size + 1023) / 1024) + c + c * marginPct / 100;
        }
    }

    // Ages of decoys from the spend-age gamma on log(seconds), fitted on BCN (reference: hldecoy.GammaPicker)
    public class HlDecoys
    {
        const double Shape = 15.53, Scale = 1 / 1.532;
        const int Target = 120, Window = 262800;
        readonly List<long> h; readonly int n; readonly double avg, unlock;

        public HlDecoys(List<long> heights, long top, int minAge)
        {
            h = heights; n = heights.Count;
            int lo = Left(top - Window + 1);
            long span = Math.Max(1, top - (lo < n ? h[lo] : top) + 1);
            avg = (double)Target * span / Math.Max(1, n - lo);
            unlock = Math.Max(1, minAge) * Target;
        }
        int Left(long x) { int a = 0, b = n; while (a < b) { int m = (a + b) / 2; if (h[m] < x) a = m + 1; else b = m; } return a; }
        int Right(long x) { int a = 0, b = n; while (a < b) { int m = (a + b) / 2; if (h[m] <= x) a = m + 1; else b = m; } return a; }

        static double Uniform() { return (BitConverter.ToUInt64(Hl.RandomBytes(8), 0) >> 11) / 9007199254740992.0; }
        static int Below(int n)
        {
            uint lim = (uint)(4294967296UL / (ulong)n * (ulong)n - 1);   // rejection sampling: no modulo bias
            for (;;) { uint x = BitConverter.ToUInt32(Hl.RandomBytes(4), 0); if (x <= lim) return (int)(x % (uint)n); }
        }
        static double Normal() { double u = 0; while (u == 0) u = Uniform(); return Math.Sqrt(-2 * Math.Log(u)) * Math.Cos(2 * Math.PI * Uniform()); }
        static double Gamma()   // Marsaglia-Tsang
        {
            double d = Shape - 1.0 / 3, c = 1 / Math.Sqrt(9 * d);
            for (;;)
            {
                double x = Normal(), v0 = 1 + c * x;
                if (v0 <= 0) continue;
                double v = v0 * v0 * v0, u = Uniform();
                if (u > 0 && Math.Log(u) < 0.5 * x * x + d - d * v + d * Math.Log(v)) return d * v * Scale;
            }
        }
        int One()
        {
            double x = Math.Exp(Gamma());
            x = x > unlock ? x - unlock : Uniform() * unlock;
            double back = Math.Floor(x / avg);
            if (!(back < n)) return -1;     // older than the whole layer: draw again
            long hb = h[n - 1 - (int)back];
            int a = Left(hb);
            return a + Below(Right(hb) - a);
        }
        public int[] Ring(int real, int size)
        {
            size = Math.Min(size, n);
            var set = new HashSet<int> { real };
            for (int t = 0; set.Count < size && t < 100 * size; t++) { int i = One(); if (i >= 0) set.Add(i); }
            if (set.Count < size)   // a tiny or very young layer: fill the rest uniformly
            {
                var rest = Enumerable.Range(0, n).Where(i => !set.Contains(i)).ToList();
                while (set.Count < size) { int k = Below(rest.Count); set.Add(rest[k]); rest.RemoveAt(k); }
            }
            var r = set.ToArray();
            Array.Sort(r);
            return r;
        }
    }

    // HTTP JSON of a layer node and its relay. The servers see finished hidden transactions only; which outputs are
    // ours is found here (every wallet downloads the same full lists).
    public class HlApi
    {
        readonly string root;
        public HlApi(string url) { root = url; }

        public Dictionary<string, object> Get(string path) { return Call(path, null); }
        public Dictionary<string, object> Post(string path, object body) { return Call(path, new JavaScriptSerializer().Serialize(body)); }

        Dictionary<string, object> Call(string path, string body)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var q = (HttpWebRequest)WebRequest.Create(root + path);
            q.Timeout = q.ReadWriteTimeout = 60000;
            q.AllowAutoRedirect = false;
            q.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            string text;
            try
            {
                if (body != null)
                {
                    var b = Encoding.UTF8.GetBytes(body);
                    q.Method = "POST"; q.ContentType = "application/json";
                    using (var s = q.GetRequestStream()) s.Write(b, 0, b.Length);
                }
                using (var r = (HttpWebResponse)q.GetResponse()) text = Read(r);
            }
            catch (WebException ex)
            {
                if (ex.Response == null) throw;
                using (var r = (HttpWebResponse)ex.Response)
                {
                    var e = Parse(Read(r));
                    throw new Exception(e != null && J.Str(e, "error").Length > 0 ? J.Str(e, "error") : "HTTP " + (int)r.StatusCode);
                }
            }
            var o = Parse(text);
            if (o == null) throw new Exception(path + ": bad answer");
            if (path != "/hl/check" && J.Str(o, "error").Length > 0) throw new Exception(J.Str(o, "error"));
            return o;
        }
        static string Read(HttpWebResponse r)
        {
            using (var s = r.GetResponseStream())
            using (var sr = new StreamReader(s, Encoding.UTF8)) return sr.ReadToEnd();
        }
        // whole numbers come back as int, long or decimal, never rounded
        static Dictionary<string, object> Parse(string t)
        {
            try { return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(t) as Dictionary<string, object>; } catch { return null; }
        }
    }

    // What a hidden transfer or withdrawal will cost, while the amount is being typed: nothing is built, no server is asked.
    // The coins are picked as in HlWallet.Build (the largest first); the exact fee is in the review.
    public class HlQuote
    {
        public ulong Amount, RelayFee, Extra, LayerFee;     // RelayFee: with one coin; Extra: added because more coins make the record larger
        public int Coins;
        public bool Enough;
        public ulong NoExtra, Max;                          // the largest amounts: without Extra, and at all
        public decimal Total { get { return (decimal)Amount + RelayFee + Extra + LayerFee; } }

        // p: the parameters of the next block; price: the relay's price for (bytes, withdrawal)
        public static HlQuote Make(IEnumerable<ulong> coins, ulong amount, bool withdrawal, HlParams p, Func<int, bool, ulong> price, int layerOutputs)
        {
            ulong limit = withdrawal ? p.U("max_pegout") : 0;
            int dests = withdrawal ? 0 : 1;
            Func<decimal, ulong> whole = v =>
            {
                if (v <= 0) return 0;
                ulong u = (ulong)Math.Min(v, long.MaxValue);
                if (limit > 0 && u > limit) u = limit;
                return withdrawal ? Hl.RoundPeg(u) : u;
            };
            Func<int, ulong> fee = m => price(HlTx.SizeOf(m, dests + 2, p.RingSize, layerOutputs, withdrawal ? Math.Max(amount, 1) : 0), withdrawal);
            var q = new HlQuote { Amount = withdrawal ? Hl.RoundPeg(amount) : amount, RelayFee = fee(1), LayerFee = p.U("min_fee") + p.U("fee_per_output") * (ulong)(dests + 2) };
            decimal sum = 0;
            ulong last = q.RelayFee;
            foreach (var c in coins.OrderByDescending(c => c).Take(16))
            {
                sum += c;
                ulong f = fee(q.Coins + 1);
                decimal room = sum - f - q.LayerFee;
                if (f == q.RelayFee) q.NoExtra = Math.Max(q.NoExtra, whole(room));
                q.Max = Math.Max(q.Max, whole(room));
                if (q.Enough) { q.Coins++; continue; }
                q.Coins++;
                last = f;
                if (room >= q.Amount) { q.Enough = true; q.used = q.Coins; }
            }
            if (q.Enough) q.Coins = q.used;
            q.Extra = last - q.RelayFee;
            return q;
        }
        int used;
    }

    // What the user confirms before anything is sent.
    public class HlPrepared
    {
        public string Kind;         // send | out | in
        public string To = "";      // hl1 or BCN address; empty: a deposit to this wallet
        public ulong Amount, RelayFee, LayerFee, Total, Room;
        public bool PayOther;
        public int PegoutDepth, Bytes;
        public byte[] Raw;
        public List<HlCoin> Coins = new List<HlCoin>();
        public string Federation, Extra, RecordHex;     // deposit: the BCN transaction to build
        public ulong CarrierFee;
        public string BinaryTx, TxHash;
    }

    // The hidden wallet of the open BCN wallet. Keys live in memory only. Calls block; use a worker thread.
    public class HlWallet
    {
        // Where deposits may go. The layer's answer is compared with this address: a wrong or hacked server must not be
        // able to send a deposit elsewhere. (Testnet layers get reset, so there the server's address is taken.)
        public const string MainFederation = "bcnZMQgKrRGiPrF9Upmqik4awTVFvYjdTbUWuZufEcfuTEyDkgAccZWU6qr8B7416piqENJ2zMqCucfbfBS24ZeN6cAb4aN4r3";
        const ulong MaxFee = 500UL * Amount.Coin;       // more than this in fees is refused: a mistake or a bad server
        const int Recheck = 30;                         // outputs asked again at every sync to notice a reorganization

        readonly object gate = new object();
        readonly HlApi api;
        readonly bool main;
        readonly HlKeys keys;
        readonly List<byte[][]> all = new List<byte[][]>();     // [P, C] of every output of the layer, by global index
        readonly List<bool> decoded = new List<bool>();
        readonly List<string> oids = new List<string>();
        readonly List<long> heights = new List<long>();
        readonly Dictionary<string, HlCoin> owned = new Dictionary<string, HlCoin>();

        public string Address { get; private set; }
        public HlParams Params { get; private set; }
        public long Top { get; private set; }
        public ulong Supply { get; private set; }
        volatile HlRelay relayInfo;

        // The relay's current prices for Quote; blocks. Without them the usual margin is assumed.
        public void FetchRelay() { relayInfo = new HlRelay(api.Get("/relay/info")); }
        public ulong Price(int size, bool withdrawal)
        {
            var r = relayInfo;
            return r != null ? r.Price(size, withdrawal) : Params.CarrierFeeSoon(Top, size, 30, withdrawal) / 100 * 105;
        }
        public HlQuote Quote(IEnumerable<ulong> coins, ulong amount, bool withdrawal) { return HlQuote.Make(coins, amount, withdrawal, Params.At(Top + 1), Price, all.Count); }

        public HlWallet(HlApi api, HlKeys keys, bool main) { this.api = api; this.keys = keys; this.main = main; Address = keys.Address; }

        long Mature { get { return Top + 1 - Params.RingMinAge; } }     // the newest height whose outputs can be spent now
        static bool IsReserved(HlCoin c) { return c.Reserved > DateTime.UtcNow; }
        public bool Spendable(HlCoin c) { return !c.Spent && !IsReserved(c) && c.Height <= Mature; }

        // Blocks until a new coin can be spent (0: now), out of Params.RingMinAge.
        public int BlocksLeft(HlCoin c) { return c.Spent || Params == null ? 0 : (int)Math.Max(0, c.Height - Mature); }

        public List<HlCoin> Coins() { lock (gate) return owned.Values.OrderByDescending(c => c.Index).ToList(); }
        public decimal Balance { get { lock (gate) return owned.Values.Where(c => !c.Spent && !IsReserved(c)).Sum(c => (decimal)c.Amount); } }
        public decimal SpendableBalance { get { lock (gate) return Params == null ? 0 : owned.Values.Where(Spendable).Sum(c => (decimal)c.Amount); } }

        // The change of transfers handed to the relay and not in the layer yet: it comes back with the next block.
        readonly Dictionary<string, decimal> change = new Dictionary<string, decimal>();     // by the first coin's key image
        public decimal PendingChange
        {
            get
            {
                lock (gate) return owned.Values.Where(c => !c.Spent && IsReserved(c) && change.ContainsKey(Hl.Hex(c.KeyImage))).Sum(c => change[Hl.Hex(c.KeyImage)]);
            }
        }

        void Reset() { all.Clear(); decoded.Clear(); oids.Clear(); heights.Clear(); owned.Clear(); }

        byte[][] Point(int i)
        {
            if (!decoded[i]) { all[i] = new[] { Hl.Decode(all[i][0]), Hl.Decode(all[i][1]) }; decoded[i] = true; }
            return all[i];
        }

        public void Sync()
        {
            lock (gate)
            {
                var st = api.Get("/hl/status");
                if (Params == null) Params = new HlParams(api.Get("/hl/params"));
                if (J.Long(st, "outputs") < all.Count) Reset();
                var reserved = owned.Values.Where(IsReserved).ToDictionary(c => Hl.Hex(c.KeyImage), c => c.Reserved);
                int from = Math.Max(0, all.Count - Recheck);
                var outs = J.Arr(api.Get("/hl/outputs?from=" + from), "outputs");
                bool changed = outs.Count < all.Count - from;
                for (int k = from; k < all.Count && !changed; k++) changed = J.Str(outs[k - from], "oid") != oids[k] || J.Long(outs[k - from], "height") != heights[k];
                if (changed) { Reset(); from = 0; outs = J.Arr(api.Get("/hl/outputs?from=0"), "outputs"); }
                var spent = new HashSet<string>(J.StrArr(api.Get("/hl/keyimages"), "key_images"), StringComparer.OrdinalIgnoreCase);
                Scan(outs.Skip(all.Count - from).ToList());
                Top = J.Long(st, "height");
                Supply = Convert.ToUInt64(st.ContainsKey("hidden_supply") ? st["hidden_supply"] : 0, CultureInfo.InvariantCulture);
                foreach (var c in owned.Values)
                {
                    DateTime t;
                    var ki = Hl.Hex(c.KeyImage);
                    c.Spent = spent.Contains(ki);
                    if (reserved.TryGetValue(ki, out t)) c.Reserved = t;
                }
            }
        }

        void Scan(List<Dictionary<string, object>> outs)
        {
            const int chunk = 4096;
            var view = Hl.ScBytes(keys.View);
            for (int s = 0; s < outs.Count; s += chunk)
            {
                int n = Math.Min(chunk, outs.Count - s);
                byte[] rs = new byte[32 * n], idx = new byte[4 * n], shared = new byte[32 * n], tags = new byte[n], ok = new byte[n];
                for (int k = 0; k < n; k++)
                {
                    var o = outs[s + k];
                    if (IsPublic(o)) continue;
                    Buffer.BlockCopy(Point32(o, "R"), 0, rs, 32 * k, 32);
                    Buffer.BlockCopy(Hl.Le32((int)J.Long(o, "n")), 0, idx, 4 * k, 4);
                }
                HlNative.hl_view_tags(n, view, rs, idx, shared, tags, ok);
                for (int k = 0; k < n; k++)
                {
                    var o = outs[s + k];
                    int i = all.Count;
                    if (J.Long(o, "i") != i || heights.Count > 0 && J.Long(o, "height") < heights[heights.Count - 1]) throw new Exception("the layer's output list is out of order");
                    byte[] p = Point32(o, "P"), c = Point32(o, "C");
                    all.Add(new[] { p, c }); decoded.Add(false); oids.Add(J.Str(o, "oid")); heights.Add(J.Long(o, "height"));
                    HlCoin coin;
                    if (IsPublic(o))    // a reward: public amount, C = amount*H
                    {
                        var h = Hl.Hs("reward", Hl.Unhex(J.Str(o, "oid")));
                        if (!Hl.Eq(Hl.Add(Hl.G(h), keys.ClaimPub), p)) continue;
                        coin = new HlCoin { Amount = Convert.ToUInt64(o["amount"], CultureInfo.InvariantCulture), Mask = 0, X = Hl.Mod(h + keys.Claim), Kind = "reward" };
                        if (!Hl.Eq(Hl.Mul(new BigInteger(coin.Amount), HPoint), c)) continue;
                    }
                    else
                    {
                        if (ok[k] == 0) throw new Exception("not a curve point");
                        if (tags[k] != (byte)J.Long(o, "tag")) continue;
                        coin = Hl.ScanOutput(keys, new HlOut { R = Point32(o, "R"), P = p, C = c, Enc = Hl.Unhex(J.Str(o, "enc")), Tag = tags[k] }, (int)J.Long(o, "n"), Hl.Sub(shared, 32 * k, 32));
                        if (coin == null) continue;
                    }
                    var pt = Point(i);
                    coin.Index = i; coin.P = pt[0]; coin.C = pt[1]; coin.Height = heights[i];
                    coin.KeyImage = Hl.KeyImage(coin.X, coin.P);
                    // the same one-time key twice has one key image: only one of the two could ever be spent, keep the larger
                    var twin = owned.FirstOrDefault(x => Hl.Eq(x.Value.KeyImage, coin.KeyImage));
                    if (twin.Value != null) { if (twin.Value.Amount >= coin.Amount) continue; owned.Remove(twin.Key); }
                    owned[oids[i]] = coin;
                }
            }
        }
        static readonly byte[] HPoint = Hl.Unhex("8b655970153799af2aeadc9ff1add0ea6c7251d54154cfa92c173a0dd39c1f94");
        static bool IsPublic(Dictionary<string, object> o) { object v; return o.TryGetValue("amount", out v) && v != null; }
        static byte[] Point32(Dictionary<string, object> o, string k) { var b = Hl.Unhex(J.Str(o, k)); if (b.Length != 32) throw new Exception("bad point length"); return b; }

        // fees on top of the amounts; ring members only from outputs that are ring_min_age blocks old
        HlTx Build(List<KeyValuePair<string, ulong>> dests, ulong fee, int ringSize, ulong pegout, string pegoutAddress, ulong pegin, List<HlCoin> used)
        {
            used.Clear();
            var tx = new HlTx { Fee = fee, Pegin = pegin, Pegout = pegout, PegoutAddress = pegoutAddress };
            int refCount = heights.TakeWhile(h => h <= Mature).Count();
            tx.RefCount = (ulong)refCount;
            decimal need = dests.Sum(d => (decimal)d.Value) + fee + pegout - pegin, total = 0;
            foreach (var c in owned.Values.Where(c => Spendable(c) && c.Index < refCount).OrderByDescending(c => c.Amount))
            {
                if (total >= need) break;
                used.Add(c); total += c.Amount;
            }
            if (total < need) throw new HlException("hl.no_funds", total, need);
            if (used.Count > 16) throw new HlException("hl.too_many");
            var masksIn = new List<BigInteger>();
            if (used.Count > 0)
            {
                var decoys = new HlDecoys(heights.Take(refCount).ToList(), Top, Params.RingMinAge);
                foreach (var c in used)
                {
                    var yp = Hl.RandomScalar();
                    masksIn.Add(yp);
                    tx.Inputs.Add(new HlTx.Input { Ring = decoys.Ring(c.Index, ringSize), Cp = Hl.Commit(yp, c.Amount), I = c.KeyImage });
                }
            }
            var outs = new List<KeyValuePair<string, ulong>>(dests);
            if (total > need) outs.Add(new KeyValuePair<string, ulong>(Address, (ulong)(total - need)));
            var masksOut = new List<BigInteger>();
            for (int n = 0; n < outs.Count; n++)
            {
                BigInteger mask;
                tx.Outputs.Add(Hl.MakeOutput(outs[n].Key, outs[n].Value, n, out mask));
                masksOut.Add(mask);
            }
            if (outs.Count > 0) tx.RangeProof = Hl.RangeProve(outs.Select(o => o.Value).ToArray(), masksOut.ToArray());
            var dg = tx.Digest();
            for (int k = 0; k < used.Count; k++)
            {
                var inp = tx.Inputs[k];
                var ring = inp.Ring.Select(i => Point(i)).ToArray();
                byte[][] rp = ring.Select(x => x[0]).ToArray(), rc = ring.Select(x => x[1]).ToArray();
                inp.Sig = Hl.ClsagSign(dg, rp, rc, inp.Cp, Array.IndexOf(inp.Ring, used[k].Index), used[k].X, Hl.Mod(used[k].Mask - masksIn[k]));
                // check our own work before it leaves this computer
                if (!Hl.Eq(inp.Sig.I, inp.I) || !Hl.ClsagVerify(dg, rp, rc, inp.Cp, inp.Sig)) throw new Exception("own signature check failed");
            }
            if (outs.Count > 0 && !Hl.RangeVerify(tx.Outputs.Select(o => o.C).ToArray(), tx.RangeProof)) throw new Exception("own range proof check failed");
            var kk = Hl.Mod(masksIn.Aggregate(BigInteger.Zero, (a, b) => a + b) - masksOut.Aggregate(BigInteger.Zero, (a, b) => a + b));
            tx.KernelSig = Hl.SchnorrSign(kk, Hl.G(kk), dg);
            return tx;
        }

        // The relay's output pays the BCN fee of the carrier transaction; its price depends on the size.
        HlTx BuildForRelay(List<KeyValuePair<string, ulong>> dests, HlParams p, HlRelay relay, ulong pegout, string pegoutAddress, List<HlCoin> used, out ulong relayFee, out ulong layerFee)
        {
            layerFee = p.U("min_fee") + p.U("fee_per_output") * (ulong)(dests.Count + 2);
            relayFee = relay.Price(1, pegout > 0 && dests.Count == 0);
            for (int k = 0; ; k++)
            {
                if ((decimal)relayFee + layerFee > MaxFee) throw new HlException("hl.fee_high", (decimal)relayFee + layerFee);
                var d = new List<KeyValuePair<string, ulong>>(dests) { new KeyValuePair<string, ulong>(relay.Address, relayFee) };
                var tx = Build(d, layerFee, p.RingSize, pegout, pegoutAddress, 0, used);
                ulong need = relay.Price(tx.Serialize().Length, tx.IsWithdrawal);
                if (relayFee == need || k >= 3 && relayFee > need) return tx;
                if (k >= 3) throw new Exception("could not settle the relay fee");
                relayFee = need;
            }
        }

        void Check(byte[] raw)
        {
            var r = api.Post("/hl/check", new Dictionary<string, object> { { "htx", Hl.Hex(raw) } });
            if (J.Bool(r, "ok")) return;
            if (J.Str(r, "error").IndexOf("not confirmed yet", StringComparison.Ordinal) >= 0) throw new HlException("hl.wait_prev");
            throw new HlException("hl.refused", J.Str(r, "error"));
        }

        // A hidden transfer to an hl1 address. Nothing is sent yet.
        public HlPrepared PrepareSend(string to, ulong amount)
        {
            byte[] v, s;
            Hl.DecodeAddress(to, out v, out s);
            lock (gate)
            {
                Sync();
                var relay = new HlRelay(api.Get("/relay/info"));
                if (to == relay.Address) throw new HlException("hl.relay_address");
                return Relayed("send", to, amount, new List<KeyValuePair<string, ulong>> { new KeyValuePair<string, ulong>(to, amount) }, relay, 0, "");
            }
        }

        // A withdrawal to a BCN address: the federation pays it once the record is pegout_depth blocks deep.
        public HlPrepared PrepareOut(string bcnAddress, ulong amount)
        {
            lock (gate)
            {
                Sync();
                if (bcnAddress == Params.FederationAddress || bcnAddress == MainFederation) throw new HlException("hl.fed_address");
                if (!BcnAddress.ChecksumOk(bcnAddress)) throw new HlException("s.bad_addr");      // the layer itself does not check it
                amount = Hl.RoundPeg(amount);
                if (amount == 0) throw new HlException("s.bad_amount");
                ulong max = Params.At(Top + 1).U("max_pegout");
                if (max > 0 && amount > max) throw new HlException("hl.pegout_limit", (decimal)max);
                return Relayed("out", bcnAddress, amount, new List<KeyValuePair<string, ulong>>(), new HlRelay(api.Get("/relay/info")), amount, bcnAddress);
            }
        }

        HlPrepared Relayed(string kind, string to, ulong amount, List<KeyValuePair<string, ulong>> dests, HlRelay relay, ulong pegout, string pegoutAddress)
        {
            var p = Params.At(Top + 1);
            var r = new HlPrepared { Kind = kind, To = to, Amount = amount, PegoutDepth = Params.PegoutDepth };
            var tx = BuildForRelay(dests, p, relay, pegout, pegoutAddress, r.Coins, out r.RelayFee, out r.LayerFee);
            r.Raw = tx.Serialize();
            r.Bytes = r.Raw.Length;
            r.Total = amount + r.RelayFee + r.LayerFee;
            Check(r.Raw);
            return r;
        }

        // Hands a prepared transfer or withdrawal to the relay. Its coins are set aside for an hour, or until the layer
        // shows them as spent.
        public string Submit(HlPrepared p)
        {
            var r = api.Post("/relay/submit", new Dictionary<string, object> { { "htx", Hl.Hex(p.Raw) } });
            lock (gate)
            {
                foreach (var c in owned.Values) if (p.Coins.Any(x => Hl.Eq(x.KeyImage, c.KeyImage))) c.Reserved = DateTime.UtcNow.AddHours(1);
                if (p.Coins.Count > 0) change[Hl.Hex(p.Coins[0].KeyImage)] = p.Coins.Sum(c => (decimal)c.Amount) - p.Total;
            }
            return J.Str(r, "carrier");
        }

        // A deposit from the main balance: the caller builds a BCN transaction that pays Amount to Federation, carries
        // Extra and has a fee of at least CarrierFee. to: another person's hl1 address, or empty for this wallet.
        // A payment to someone keeps the exact amount; an own deposit is rounded (see RoundPeg). A deposit above the
        // layer's room would stay with the federation, so 5 % of the room is kept free for others' deposits on the way.
        public HlPrepared PrepareIn(ulong amount, string to)
        {
            bool other = !string.IsNullOrEmpty(to) && to != Address;
            if (other) { byte[] v, s; Hl.DecodeAddress(to, out v, out s); }
            lock (gate)
            {
                Sync();
                var p = Params.At(Top + 1);
                if (other)
                {
                    string relay = null;
                    try { relay = J.Str(api.Get("/relay/info"), "address"); } catch { }
                    if (relay == to) throw new HlException("hl.relay_address");
                }
                var fed = p.FederationAddress;
                if (main ? fed != MainFederation : fed.Length == 0) throw new HlException("hl.fed_changed");
                if (!other) amount = Hl.RoundPeg(amount);
                ulong fee = p.U("pegin_fee");
                // the fee comes from the server's parameters: the same ceiling as for every other fee
                if (fee > MaxFee) throw new HlException("hl.fee_high", (decimal)fee);
                if (amount <= fee) throw new HlException("s.bad_amount");
                var r = new HlPrepared { Kind = "in", To = other ? to : "", PayOther = other, Amount = amount, LayerFee = fee, Federation = fed };
                ulong max = p.U("max_supply");
                // The main layer has a deposit limit, and a deposit above it stays with the federation. A server that
                // does not name the limit is wrong or hacked: no deposit without knowing the room.
                if (main && max == 0) throw new Exception("the layer's server did not name its deposit limit (max_supply)");
                if (max > 0)
                {
                    r.Room = max > Supply ? max - Supply : 0;
                    if (amount > r.Room / 100 * 95) throw new HlException("hl.layer_full", (decimal)(r.Room / 100 * 95));
                }
                var tx = Build(new List<KeyValuePair<string, ulong>> { new KeyValuePair<string, ulong>(other ? to : Address, amount - fee) }, fee, p.RingSize, 0, "", amount, r.Coins);
                r.Raw = tx.Serialize();
                r.Bytes = r.Raw.Length;
                r.RecordHex = Hl.Hex(r.Raw);
                r.Extra = Hl.Hex(tx.ToExtra());
                r.CarrierFee = Params.CarrierFeeSoon(Top, r.Bytes);
                if (r.CarrierFee > MaxFee) throw new HlException("hl.fee_high", (decimal)r.CarrierFee);
                return r;
            }
        }

        // Right before a prepared deposit is sent: the layer is read again, because others may have deposited while the
        // user was reading the confirmation. (The layer's node cannot dry-run a deposit: it needs the BCN transaction.)
        public void RecheckIn(HlPrepared p)
        {
            lock (gate)
            {
                Sync();
                var q = Params.At(Top + 1);
                if (q.FederationAddress != p.Federation || main && p.Federation != MainFederation) throw new HlException("hl.fed_changed");
                ulong max = q.U("max_supply");
                if (main && max == 0) throw new Exception("the layer's server did not name its deposit limit (max_supply)");
                if (max > 0)
                {
                    ulong room = max > Supply ? max - Supply : 0;
                    if (p.Amount > room / 100 * 95) throw new HlException("hl.layer_full", (decimal)(room / 100 * 95));
                }
            }
        }
    }
}
