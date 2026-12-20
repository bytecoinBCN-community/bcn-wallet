using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;

namespace BcnWallet
{
    // UI strings. Each language is an embedded "lang/<code>.txt" with "key = value" lines
    // (same idea as the site's i18n/*.txt). Missing keys fall back to English, then to the key itself.
    // A translation can be overridden or added without rebuilding: put <code>.txt into a "lang" folder next to the exe.
    public static class L
    {
        public static readonly string[] Codes = { "uk", "en", "es", "pt", "tr", "id", "vi", "zh",
            "de", "fr", "it", "bg", "hu", "ja", "ko", "hi", "th", "ar", "fa", "ur" };
        public static readonly string[] Names = { "Українська", "English", "Español", "Português", "Türkçe", "Bahasa Indonesia", "Tiếng Việt", "中文",
            "Deutsch", "Français", "Italiano", "Български", "Magyar", "日本語", "한국어", "हिन्दी", "ไทย", "العربية", "فارسی", "اردو" };

        // Languages of bytecoin.community; the others link to its English pages.
        public static readonly string[] SiteCodes = { "uk", "en", "es", "pt", "tr", "id", "vi", "zh" };

        // Written right to left: the window is mirrored, addresses, amounts and QR codes stay left to right.
        public static bool Rtl { get { return Code == "ar" || Code == "fa" || Code == "ur"; } }

        public static string CultureName { get { return Code == "zh" ? "zh-CN" : Code ?? "en"; } }

        // Segoe UI covers Latin, Cyrillic, Greek, Arabic and Vietnamese. The script font comes right after it, so that
        // Han characters in Japanese use Japanese glyph forms (not Chinese ones) and Devanagari/Thai/Hangul look native.
        public static string Font
        {
            get
            {
                string script;
                switch (Code)
                {
                    case "ja": script = "Yu Gothic UI, Meiryo UI, "; break;
                    case "ko": script = "Malgun Gothic, "; break;
                    case "zh": script = "Microsoft YaHei UI, "; break;
                    case "hi": script = "Nirmala UI, "; break;
                    case "th": script = "Leelawadee UI, "; break;
                    default: script = ""; break;
                }
                return "Segoe UI Variable Text, Segoe UI, " + script + "Microsoft YaHei UI, Nirmala UI, Leelawadee UI, Malgun Gothic";
            }
        }

        static Dictionary<string, string> cur = new Dictionary<string, string>();
        static Dictionary<string, string> en = new Dictionary<string, string>();
        public static string Code { get; private set; }

        public static string FromSystem()
        {
            string two = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.ToLowerInvariant();
            return Array.IndexOf(Codes, two) >= 0 ? two : "en";
        }

        public static void Set(string setting)
        {
            string code = setting == null || setting == "system" || Array.IndexOf(Codes, setting) < 0 ? FromSystem() : setting;
            en = Load("en");
            cur = code == "en" ? en : Load(code);
            Code = code;
            try
            {
                var ci = CultureInfo.GetCultureInfo(CultureName);
                System.Threading.Thread.CurrentThread.CurrentUICulture = ci;
            }
            catch { }
        }

        static Dictionary<string, string> Load(string code)
        {
            var d = new Dictionary<string, string>();
            string text = null;
            try
            {
                using (var st = Assembly.GetExecutingAssembly().GetManifestResourceStream("BcnWallet.lang." + code + ".txt"))
                    if (st != null) using (var r = new StreamReader(st, Encoding.UTF8)) text = r.ReadToEnd();
            }
            catch { }
            Parse(text, d);
            try
            {
                var local = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "lang", code + ".txt");
                if (File.Exists(local)) Parse(File.ReadAllText(local, Encoding.UTF8), d);
            }
            catch { }
            return d;
        }

        static void Parse(string text, Dictionary<string, string> d)
        {
            if (text == null) return;
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.Length == 0 || line[0] == '#') continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                d[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim().Replace("\\n", "\n");
            }
        }

        public static string T(string key)
        {
            string v;
            if (cur.TryGetValue(key, out v) && v.Length > 0) return Rtl ? MarkLatin(v) : v;
            if (en.TryGetValue(key, out v) && v.Length > 0) return v;
            return key;
        }

        // Latin names with a hyphen and a number written into RTL translations ("LGPL-3.0", "SHA-256") come out
        // reversed ("3.0-LGPL"); mark them like F's values so U.SetText shows them left-to-right.
        static readonly System.Text.RegularExpressions.Regex LatinTerm =
            new System.Text.RegularExpressions.Regex(@"(?<![\w.\-])[A-Za-z][A-Za-z0-9]*-[0-9][A-Za-z0-9.]*(?<!\.)");
        static string MarkLatin(string s) { return LatinTerm.Replace(s, m => "‎‭" + m.Value + "‬‎"); }

        public static string F(string key, params object[] args)
        {
            if (Rtl && args != null)
            {
                // URLs, paths, addresses and numbers inside a right-to-left sentence would otherwise be split up by the
                // bidi algorithm ("https://" ... ":443"): mark each such value (LRM LRO ... PDF LRM); U.SetText turns the marked part into a left-to-right Span, since WPF ignores these characters.
                var a = new object[args.Length];
                for (int i = 0; i < args.Length; i++)
                {
                    var s = Convert.ToString(args[i], CultureInfo.CurrentCulture);
                    a[i] = s != null && s.Length > 0 && !HasRtlLetters(s) ? "\u200E\u202D" + s + "\u202C\u200E" : args[i];
                }
                args = a;
            }
            try { return string.Format(T(key), args); } catch { return T(key); }
        }

        static bool HasRtlLetters(string s)
        {
            foreach (char c in s) if ((c >= '֐' && c <= 'ࣿ') || (c >= 'יִ' && c <= 'ﻼ')) return true;
            return false;
        }
    }
}
