using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace BcnWallet
{
    // "Hidden BCN": the balance with hidden amounts (Hidden.cs) of the open wallet: receive, send, deposit from the main
    // balance, withdraw to it. The keys are derived from the 24 words after the password is entered and are dropped when
    // the wallet is closed; nothing of it is stored.
    public partial class MainWindow
    {
        const long PayoutFee = 1000000;     // what the federation keeps of a mainnet payout (its policy, not in the layer's parameters)
        HlWallet hid;
        bool hidBusy;
        string hidError;
        DispatcherTimer hidTimer;
        StackPanel hidBody;
        U.Pill hidPill;
        bool hidShowSpent;

        void DropHidden()
        {
            hid = null; hidError = null;
            hidSent.Clear(); hidOut.Clear(); hidShowSpent = false;
            if (hidTimer != null) { hidTimer.Stop(); hidTimer = null; }
        }

        // ---------------------------------------------------------------- what is on its way
        // Deposits are found in the wallet's own history (payments to the federation), so they are shown after a restart
        // too. hidSent bridges the seconds until walletd lists a new one. Withdrawals are known only until the wallet is closed.
        class HidOut { public decimal Amount; public long From; public int Depth; }
        readonly Dictionary<string, decimal> hidSent = new Dictionary<string, decimal>();
        readonly List<HidOut> hidOut = new List<HidOut>();
        string hidTrack = "";       // what the page shows now, to redraw it only after a change

        static int BlockMinutes(int blocks) { return Math.Max(1, blocks) * 2; }

        // amount and block (0: not in a block yet) of the deposits that the layer has not read yet
        List<KeyValuePair<decimal, long>> DepositsOnTheWay()
        {
            var r = new List<KeyValuePair<decimal, long>>();
            if (hid == null || hid.Params == null) return r;
            var seen = new HashSet<string>();
            if (snap != null) foreach (var t in snap.Recent)
            {
                if (t.Net >= 0 || t.Counterparty == null || !IsFederation(t.Counterparty)) continue;
                seen.Add(t.Hash);
                if (t.Confirmed && t.Height <= hid.Top) continue;     // the layer has read this block
                r.Add(new KeyValuePair<decimal, long>(-(decimal)t.Net - t.Fee, t.Confirmed ? t.Height : 0));
            }
            foreach (var h in hidSent.Keys.Where(seen.Contains).ToList()) hidSent.Remove(h);
            foreach (var a in hidSent.Values) r.Add(new KeyValuePair<decimal, long>(a, 0));
            return r;
        }

        void OnHiddenSnapshot()
        {
            if (hid == null || currentPage != PgHidden || overlay.Visibility == Visibility.Visible) return;
            if (string.Join(";", DepositsOnTheWay()) != hidTrack) RenderHidden();
        }

        void Track(StackPanel sp, string text, double done, double of)
        {
            sp.Children.Add(Para(text, "Warn", 12));
            var bar = new ProgressBar { Height = 6, Minimum = 0, Maximum = Math.Max(1, of), Value = done, IsIndeterminate = of <= 0, Margin = new Thickness(0, 6, 0, 0), BorderThickness = new Thickness(0) };
            bar.SetResourceReference(Control.ForegroundProperty, "Accent");
            bar.SetResourceReference(Control.BackgroundProperty, "Track");
            AutomationProperties.SetAutomationId(bar, "HiddenProgress");
            sp.Children.Add(bar);
        }

        void RenderTracking(StackPanel sp)
        {
            var dep = DepositsOnTheWay();
            hidTrack = string.Join(";", dep);
            Func<decimal, string> sum = v => S.HideBalance ? "•••" : HlFmt(v);
            foreach (var d in dep.Take(3))
                Track(sp, d.Value == 0 ? L.F("hl.track_sent", sum(d.Key)) : L.F("hl.track_mined", sum(d.Key), Num(d.Value)), 0, 0);
            int age = hid.Params.RingMinAge;
            foreach (var g in hid.Coins().Where(c => hid.BlocksLeft(c) > 0).GroupBy(c => hid.BlocksLeft(c)).OrderBy(g => g.Key).Take(3))
                Track(sp, L.F("hl.track_conf", sum(g.Sum(c => (decimal)c.Amount)), Math.Max(0, age - g.Key), age, BlockMinutes(g.Key)), Math.Max(0, age - g.Key), age);
            hidOut.RemoveAll(o => hid.Top > o.From + o.Depth + 3);
            foreach (var o in hidOut.Take(3))
            {
                int left = (int)Math.Max(1, o.From + 1 + o.Depth - hid.Top);
                Track(sp, L.F("hl.track_out", sum(o.Amount), left, BlockMinutes(left)), o.Depth + 1 - left, o.Depth + 1);
            }
        }

        FrameworkElement BuildHidden()
        {
            var sp = Page();
            hidPill = U.MakePill();
            sp.Children.Add(U.Columns("1*", U.H(12, U.H1(L.T("hl.title")), U.Badge(L.T(Chain.Test ? "hl.test_badge" : "hl.test_badge_main"))), "auto", hidPill.Root));
            hidBody = new StackPanel();
            sp.Children.Add(hidBody);
            RenderHidden();
            return U.Scroll(sp);
        }

        static string HlFmt(decimal atomic)
        {
            if (atomic <= long.MaxValue) return Amount.Format((long)atomic);
            return (atomic / Amount.Coin).ToString("0.00######", CultureInfo.InvariantCulture);
        }

        static string HlError(Exception ex)
        {
            var h = ex as HlException;
            if (h != null) return L.F(h.Key, h.Args.Select(a => a is decimal ? HlFmt((decimal)a) : a).ToArray());
            var r = ex as RpcException;
            if (r != null) return r.Code == -301 ? L.T("s.no_funds") : r.Code == -302 ? L.T("s.too_big") : r.Code == -303 ? L.T("s.no_anon") : r.Message;
            var web = ex as WebException;
            if (web != null) return NoNet(web) ? L.F("hl.no_net", new Uri(Chain.LayerApi).Host) : L.T("hl.layer_down_text") + "\n" + ex.Message;
            return L.F("hl.failed", ex.Message);
        }

        // no network or no answer; a certificate problem is not one of these and keeps its own text
        static bool NoNet(WebException ex)
        {
            switch (ex.Status)
            {
                case WebExceptionStatus.NameResolutionFailure:
                case WebExceptionStatus.ProxyNameResolutionFailure:
                case WebExceptionStatus.ConnectFailure:
                case WebExceptionStatus.ConnectionClosed:
                case WebExceptionStatus.KeepAliveFailure:
                case WebExceptionStatus.ReceiveFailure:
                case WebExceptionStatus.SendFailure:
                case WebExceptionStatus.Timeout: return true;
            }
            return false;
        }

        // ---------------------------------------------------------------- open
        void OpenHidden(Action then)
        {
            if (hid != null) { if (then != null) then(); return; }
            AskPassword(L.T("hl.title"), L.T("hl.open_pw"), pw =>
            {
                if (pw != W.Password) { Error(L.T("err.207")); return; }
                ShowProgress(L.T("hl.title"), L.T("hl.deriving"));
                HlWallet w = null;
                Run(() =>
                {
                    HlNative.Load();
                    var words = W.ExportSecret(pw);
                    // hidden keys come from the phrase alone; a phrase with a BIP39 passphrase would give other wallets' keys
                    if (WalletService.AddressOfMnemonic(words, "") != W.Info.FirstAddress) throw new HlException("hl.passphrase");
                    var seed = Hl.Bip39Seed(words);
                    try { w = new HlWallet(new HlApi(Chain.LayerApi), HlKeys.FromSeed(seed), !Chain.Test); }
                    finally { Array.Clear(seed, 0, seed.Length); }
                    OnProgress(L.T("hl.syncing"));
                    w.Sync();
                }, () =>
                {
                    CloseModal();
                    if (!W.IsOpen) return;
                    hid = w; hidError = null;
                    hidTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
                    hidTimer.Tick += (a, b) => { if (currentPage == PgHidden && IsVisible && overlay.Visibility != Visibility.Visible) SyncHidden(); };
                    hidTimer.Start();
                    RenderHidden();
                    if (then != null) then();
                }, ex => { CloseModal(); Error(HlError(ex)); });
            }, W.File);
        }

        void SyncHidden()
        {
            var w = hid;
            if (w == null || hidBusy) return;
            hidBusy = true;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Exception err = null;
                try { w.Sync(); } catch (Exception ex) { err = ex; }
                Dispatcher.BeginInvoke(new Action(() => { hidBusy = false; if (hid == w) { hidError = err == null ? null : err is WebException ? HlError(err) : L.T("hl.layer_down_text") + "\n" + HlError(err); RenderHidden(); } }));
            });
        }

        // ---------------------------------------------------------------- page
        TextBlock Para(string text, string fg = "Text", double top = 10, double size = 13)
        {
            var t = U.T(text, size, fg);
            t.Margin = new Thickness(0, top, 0, 0);
            return t;
        }

        void RenderHidden()
        {
            if (hidBody == null) return;
            hidBody.Children.Clear();
            hidPill.Root.Visibility = hid == null ? Visibility.Collapsed : Visibility.Visible;
            if (hid == null)
            {
                bool can = W.Info != null && W.Info.Type == "amethyst" && !W.Info.ViewOnly;
                var c = new StackPanel();
                c.Children.Add(Para(L.T(Chain.Test ? "hl.about" : "hl.about_main"), "Text", 0));
                if (!Chain.Test) c.Children.Add(WarnBox(L.T("hl.beta_main")));
                c.Children.Add(Para(L.F("hl.server_note", new Uri(Chain.LayerApi).Host), "Muted", 14, 12));
                if (can)
                {
                    var open = U.Btn(L.T("hl.open"), "Primary", (a, b) => OpenHidden(null), U.IcEye);
                    open.HorizontalAlignment = HorizontalAlignment.Left;
                    open.Margin = new Thickness(0, 16, 0, 0);
                    c.Children.Add(open);
                }
                else c.Children.Add(Para(L.T("hl.only_amethyst"), "Warn", 16));
                var ic = U.Card(c);
                ic.Margin = new Thickness(0, 20, 0, 0);
                hidBody.Children.Add(ic);
                return;
            }
            if (hidError != null) hidPill.Set(L.T("hl.layer_down"), "Warn", "Warn", "WarnBg");
            else hidPill.Set(L.F("hl.layer_pill", Num(hid.Top)).Replace("\u200E", "").Replace("\u202D", "").Replace("\u202C", ""), "Good", "GoodDot", "GoodBg");
            if (hidError != null)
            {
                var w = WarnBox(hidError);
                w.Margin = new Thickness(0, 16, 0, 0);
                hidBody.Children.Add(w);
            }

            // balance
            var left = new StackPanel();
            decimal bal = hid.Balance, sp = hid.SpendableBalance;
            left.Children.Add(U.T(L.T("hl.balance"), 13, "Muted"));
            var bt = U.T(S.HideBalance ? "••••••" : HlFmt(bal) + " BCN", 32, "Text", true);
            bt.Margin = new Thickness(0, 6, 0, 0);
            AutomationProperties.SetAutomationId(bt, "HiddenBalance");
            left.Children.Add(bt);
            if (sp != bal && !S.HideBalance) left.Children.Add(Para(L.F("hl.spendable", HlFmt(sp)), "Muted", 4));
            decimal pend = hid.PendingChange;
            if (pend > 0 && !S.HideBalance) left.Children.Add(Para(L.F("ov.locked", HlFmt(pend) + " BCN"), "Warn", 4));
            RenderTracking(left);
            var btns = new WrapPanel { Margin = new Thickness(0, 16, 0, 0) };
            Action<string, string, string, string> add = (text, mode, style, icon) =>
            {
                var b = U.Btn(text, style, (x, y) => HiddenForm(mode, "", "", null, false), icon);
                b.Margin = new Thickness(0, 0, 10, 8);
                b.IsEnabled = hidError == null;
                btns.Children.Add(b);
            };
            add(L.T("hl.send"), "send", "Primary", U.IcSend);
            add(L.T("hl.in"), "in", "Secondary", U.IcDownload);
            add(L.T("hl.out"), "out", "Secondary", U.IcExternal);
            if (Chain.Test)
            {
                var f = U.Btn(L.T("hl.faucet"), "Secondary", (a, b) => HiddenFaucet(), U.IcPlus);
                f.Margin = new Thickness(0, 0, 10, 8);
                btns.Children.Add(f);
            }
            left.Children.Add(btns);

            // address
            var right = new StackPanel();
            right.Children.Add(U.T(L.T("hl.address_label"), 13, "Muted"));
            var ad = U.T(hid.Address, 12, "Text");
            ad.FontFamily = U.Mono; ad.FlowDirection = FlowDirection.LeftToRight; ad.Margin = new Thickness(0, 8, 0, 0);
            right.Children.Add(ad);
            var copy = U.Btn(L.T("b.copy_addr"), "Secondary", (a, b) => { Copy(hid.Address); Toast(L.T("toast.copied")); }, U.IcCopy);
            var qr = U.Btn("QR", "Secondary", (a, b) => HiddenQr(), U.IcReceive);
            copy.Margin = new Thickness(0, 0, 10, 0);
            var ab = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
            ab.Children.Add(copy); ab.Children.Add(qr);
            right.Children.Add(ab);
            var row = U.Columns("1.3*", U.Card(left), 14, null, "1*", U.Card(right));
            row.Margin = new Thickness(0, 20, 0, 0);
            hidBody.Children.Add(row);

            // coins
            var list = new StackPanel();
            var coins = hid.Coins();
            list.Children.Add(U.Columns("1*", U.H2(L.T("hl.outputs")), "auto", U.Btn(L.T("set.refresh"), "Small", (a, b) => SyncHidden(), U.IcRefresh)));
            var shown = hidShowSpent ? coins : coins.Where(c => !c.Spent).ToList();
            if (shown.Count == 0) list.Children.Add(Para(L.T("hl.none"), "Muted"));
            foreach (var c in shown.Take(200))
            {
                bool ready = hid.Spendable(c), wait = !c.Spent && !ready;
                var t = U.T(L.T(c.Kind == "hidden" ? "hl.out_hidden" : "hl.out_faucet"), 14, c.Spent ? "Muted" : "Text");
                int more = hid.BlocksLeft(c), age = hid.Params.RingMinAge;
                var st = U.T((more > 0 ? L.F("hl.out_conf", Math.Max(0, age - more), age) : L.T(c.Spent ? "hl.out_spent" : ready ? "hl.out_ready" : "hl.out_wait")) + " · " + L.T("tx.height") + " " + Num(c.Height), 12, wait ? "Warn" : "Muted");
                var am = U.T(S.HideBalance ? "•••" : HlFmt(c.Amount), 14, c.Spent ? "Muted" : "Good", true);
                am.VerticalAlignment = VerticalAlignment.Center;
                var r = U.Columns("1*", U.V(2, t, st), "auto", am);
                r.Margin = new Thickness(0, 12, 0, 0);
                list.Children.Add(r);
            }
            int spent = coins.Count(c => c.Spent);
            if (spent > 0)
            {
                var sl = U.ActionLink(hidShowSpent ? L.T("hl.hide_spent") : U.NoMarks(L.F("hl.show_spent", spent)), () => { hidShowSpent = !hidShowSpent; RenderHidden(); }, 13);
                sl.HorizontalAlignment = HorizontalAlignment.Left;
                sl.Margin = new Thickness(0, 16, 0, 0);
                list.Children.Add(sl);
            }
            var lc = U.Card(list);
            lc.Margin = new Thickness(0, 14, 0, 0);
            hidBody.Children.Add(lc);
            hidBody.Children.Add(Para(L.T(Chain.Test ? "hl.about" : "hl.about_main"), "Muted", 14, 12));
            if (!Chain.Test) hidBody.Children.Add(WarnBox(L.T("hl.beta_main")));
        }

        void HiddenQr()
        {
            WrapPanel bp;
            var sp = Dialog(L.T("hl.receive_title"), L.T("hl.qr_hint"), out bp);
            var img = new Image { Width = 300, Height = 300, Stretch = Stretch.Uniform, FlowDirection = FlowDirection.LeftToRight, Source = Qr.Image(hid.Address) };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);
            sp.Children.Add(new Border { CornerRadius = new CornerRadius(8), Background = Brushes.White, Padding = new Thickness(10), Child = img, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 0) });
            bp.Children.Add(U.Btn(L.T("b.close"), "Primary", (a, b) => CloseModal()));
            sp.Children.Add(bp);
            ShowModal(sp);
        }

        void HiddenFaucet()
        {
            var w = hid;
            ShowProgress(L.T("hl.faucet"), L.T("hl.faucet_busy"));
            Dictionary<string, object> r = null;
            Run(() => r = new HlApi(Chain.LayerApi).Post("/faucet", new Dictionary<string, object> { { "address", w.Address } }),
                () => Info(L.T("hl.faucet"), L.F("hl.faucet_sent", Amount.Format(J.Long(r, "amount")))), ex => Error(HlError(ex)));
        }

        // ---------------------------------------------------------------- send / deposit / withdraw
        // mode: "send" a hidden transfer, "in" from the main balance (to this hidden balance, or to somebody's: other), "out" to a BCN address
        void HiddenForm(string mode, string to, string amountText, string error, bool other)
        {
            if (hid == null) return;
            WrapPanel bp;
            var sp = Dialog(L.T(mode == "in" ? (other ? "hl.pay" : "hl.in") : mode == "out" ? "hl.out" : "hl.send"), null, out bp);
            sp.MinWidth = 500;
            if (mode == "out" && to.Length == 0) to = W.Info.FirstAddress;
            bool needTo = mode != "in" || other;
            TextBox addr = null, amt = U.Field(amountText, L.T("s.amount"));
            amt.FontSize = 15;
            if (mode == "in")
            {
                RadioButton[] segs;
                var seg = U.Segmented("hldest", new[] { L.T("hl.dest_me"), L.T("hl.dest_other") }, new[] { "me", "other" }, other ? "other" : "me",
                    v => { if ((v == "other") != other) Dispatcher.BeginInvoke(new Action(() => HiddenForm("in", "", amt.Text, null, v == "other"))); }, out segs, 1);
                var sl = U.Labeled(L.T("hl.dest"), seg);
                sl.Margin = new Thickness(0, 14, 0, 0);
                sp.Children.Add(sl);
            }
            if (needTo)
            {
                string label = L.T(mode == "out" ? "hl.out_to" : mode == "send" ? "hl.to_any" : "hl.to");
                addr = U.Field(to, label);
                addr.Height = 66; addr.TextWrapping = TextWrapping.Wrap; addr.VerticalContentAlignment = VerticalAlignment.Top; addr.Padding = new Thickness(10, 8, 10, 8);
                var al = U.Labeled(label, addr);
                al.Margin = new Thickness(0, 14, 0, 0);
                sp.Children.Add(al);
            }
            var avail = mode == "in" ? Amount.Format(snap != null ? snap.Spendable : 0) : HlFmt(hid.SpendableBalance);
            var coins = mode == "in" ? new List<ulong>() : hid.Coins().Where(hid.Spendable).Select(c => c.Amount).ToList();
            var w = hid;
            Func<bool> isOut = () => mode == "out" || mode == "send" && IsBcn(addr.Text.Trim());
            FrameworkElement amtRow = amt;
            if (mode != "in")
            {
                var all = U.Btn(L.T("s.all"), "Small", (a, b) => { var m = w.Quote(coins, 0, isOut()).Max; if (m > 0) amt.Text = Amount.Plain((long)m); });
                all.Margin = new Thickness(10, 0, 0, 0);
                amtRow = U.Columns("1*", amt, "auto", all);
            }
            var aml = U.Labeled(L.T("s.amount"), amtRow, L.T("ov.available") + ": " + avail + " BCN");
            aml.Margin = new Thickness(0, 14, 0, 0);
            sp.Children.Add(aml);
            var young = mode == "in" ? new List<HlCoin>() : hid.Coins().Where(c => hid.BlocksLeft(c) > 0).ToList();
            if (young.Count > 0) sp.Children.Add(Para(L.F("hl.wait_more", HlFmt(young.Sum(c => (decimal)c.Amount)), BlockMinutes(young.Max(c => hid.BlocksLeft(c)))), "Warn", 6, 12));
            // what it will cost, updated with every keystroke; the exact fee is in the review
            var lines = new StackPanel();
            var quote = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(14, 4, 14, 12), Margin = new Thickness(0, 14, 0, 0), Child = lines };
            quote.SetResourceReference(Border.BackgroundProperty, "Bg");
            quote.SetResourceReference(Border.BorderBrushProperty, "Line");
            sp.Children.Add(quote);
            var plainNote = Para("", "Muted", 12, 12);
            sp.Children.Add(plainNote);
            var info = Para("", "Muted", 8, 12); info.Visibility = Visibility.Collapsed;
            var how = U.ActionLink(L.T("hl.how"), () => info.Visibility = info.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible, 12);
            how.HorizontalAlignment = HorizontalAlignment.Left; how.Margin = new Thickness(0, 10, 0, 0);
            sp.Children.Add(how); sp.Children.Add(info);
            Action show = () => HiddenQuote(lines, w, mode, other, isOut(), coins, amt);
            Action hint = () =>
            {
                bool o = isOut();
                info.Text = L.T(o ? "hl.out_note" : mode == "send" ? "hl.fee_note" : other ? "hl.pay_note" : "hl.in_note");
                bool stranger = o && addr.Text.Trim() != W.Info.FirstAddress;
                U.SetText(plainNote, !o ? "" : L.T("hl.q_public") + (stranger ? "\n\n" + L.F("hl.plain_note", w.Params.PegoutDepth) : ""));
                plainNote.Visibility = o ? Visibility.Visible : Visibility.Collapsed;
                show();
            };
            if (addr != null) addr.TextChanged += (a, b) => hint();
            hint();
            if (mode != "in") Run(() => w.FetchRelay(), () => { if (hid == w && modalCard.Child == sp) show(); }, ex => { });
            var err = Para(error ?? "", "Bad", 12);
            var gone = new Style(typeof(TextBlock));       // no empty line while there is no error
            var empty = new Trigger { Property = TextBlock.TextProperty, Value = "" };
            empty.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Collapsed));
            gone.Triggers.Add(empty); err.Style = gone;
            sp.Children.Add(err);
            amt.TextChanged += (a, b) => { err.Text = ""; show(); };
            var no = U.Btn(L.T("b.cancel"), "Secondary", (a, b) => CloseModal());
            no.Margin = new Thickness(0, 0, 10, 0);
            var go = U.Btn(L.T("s.review"), "Primary", (a, b) =>
            {
                long v;
                var dest = needTo ? addr.Text.Trim() : "";
                bool plain = mode == "send" && RxAddress.IsMatch(dest);
                if (plain && !IsBcn(dest)) { err.Text = L.T("s.bad_addr"); return; }
                if (plain && IsFederation(dest)) { err.Text = L.T("hl.fed_address"); return; }
                if (needTo && mode != "out" && !plain && !Hl.LooksLikeAddress(dest)) { err.Text = L.T("hl.bad_address"); return; }
                if (mode == "send" && dest == hid.Address) { err.Text = L.T("s.self"); return; }
                if (mode == "out" && !IsBcn(dest)) { err.Text = L.T("s.bad_addr"); return; }
                if (mode == "out" && IsFederation(dest)) { err.Text = L.T("hl.fed_address"); return; }
                if (!Amount.TryParse(amt.Text, out v) || v <= 0) { err.Text = L.T("s.bad_amount"); return; }
                if (mode == "in" && (snap == null || !snap.Synced)) { err.Text = L.T("s.not_synced"); return; }
                if (plain)
                {
                    // someone expects exactly this amount: never round it down silently
                    ulong low = Hl.RoundPeg((ulong)v), step = 1;
                    for (ulong t = (ulong)v; t >= 100; t /= 10) step *= 10;
                    if (low != (ulong)v) { err.Text = L.F("hl.plain_round", HlFmt(low), HlFmt((decimal)low + step)); return; }
                }
                PrepareHidden(mode, dest, v, amt.Text, other);
            }, U.IcSend);
            go.IsDefault = true;
            bp.Children.Add(no); bp.Children.Add(go);
            sp.Children.Add(bp);
            ShowModal(sp, true, 600);
            if (mode == "out" || to.Length > 0) Dispatcher.BeginInvoke(new Action(() => { amt.Focus(); amt.CaretIndex = amt.Text.Length; }), DispatcherPriority.Input);     // the address is filled in already
        }

        // The lines under the amount: what arrives, each fee, the total.
        void HiddenQuote(StackPanel box, HlWallet w, string mode, bool other, bool isOut, List<ulong> coins, TextBox amt)
        {
            box.Children.Clear();
            long v;
            if (!Amount.TryParse(amt.Text, out v) || v < 0) v = 0;
            Action<string, string, string, bool> line = (k, val, fg, bold) =>
            {
                var t = U.T(val, 13, fg, bold);
                t.FlowDirection = FlowDirection.LeftToRight; t.TextWrapping = TextWrapping.NoWrap; t.VerticalAlignment = VerticalAlignment.Center;
                var name = U.T("", 13, bold ? "Text" : "Muted", bold);
                U.SetText(name, k);
                var r = U.Columns("1*", name, 14, null, "auto", t);
                r.Margin = new Thickness(0, 8, 0, 0);
                AutomationProperties.SetName(t, U.NoMarks(k) + ": " + val);
                box.Children.Add(r);
            };
            Func<decimal, string> about = x => "≈ " + HlFmt(x) + " BCN";
            if (mode == "in")
            {
                var p = w.Params.At(w.Top + 1);
                ulong a = other ? (ulong)v : Hl.RoundPeg((ulong)v), lf = p.U("pegin_fee"), miner = w.Params.CarrierFeeSoon(w.Top, 1);
                line(L.T("hl.q_get"), a > lf ? HlFmt(a - lf) + " BCN" : "—", "Good", true);
                line(L.T("hl.bcn_fee"), about(miner), "Text", false);
                if (lf > 0) line(L.T("hl.layer_fee"), HlFmt(lf) + " BCN", "Text", false);
                line(L.T("s.total"), a > 0 ? about((decimal)a + miner) : "—", "Text", true);
                return;
            }
            var q = w.Quote(coins, (ulong)v, isOut);
            decimal payout = isOut && !Chain.Test ? PayoutFee : 0;      // the federation keeps it from the payout
            line(L.T("hl.q_get"), q.Amount > payout ? (payout > 0 ? about(q.Amount - payout) : HlFmt(q.Amount) + " BCN") : "—", "Good", true);
            line(L.T("hl.relay_fee"), about(q.RelayFee), "Text", false);
            line(L.T("hl.layer_fee"), HlFmt(q.LayerFee) + " BCN", "Text", false);
            if (q.Amount > 0 && q.Extra > 0) line(L.F("hl.q_extra", q.Coins), about(q.Extra), "Warn", false);
            line(L.T("s.total"), q.Amount > 0 ? about(q.Total) : "—", "Text", true);
            if (q.Amount == 0) return;
            Action<string, ulong> offer = (key, sum) =>
            {
                var l = U.ActionLink(U.NoMarks(L.F(key, HlFmt(sum))), () => { amt.Text = Amount.Plain((long)sum); amt.Focus(); amt.CaretIndex = amt.Text.Length; }, 12);
                l.TextWrapping = TextWrapping.Wrap; l.HorizontalAlignment = HorizontalAlignment.Left; l.Margin = new Thickness(0, 8, 0, 0);
                box.Children.Add(l);
            };
            if (!q.Enough)
            {
                var no = Para("", "Bad", 10, 12);
                U.SetText(no, L.F("hl.no_funds", HlFmt(coins.Sum(c => (decimal)c)), HlFmt(q.Total)));
                box.Children.Add(no);
                if (q.Max > 0) offer("hl.q_max", q.Max);
            }
            if (q.Extra > 0 && q.NoExtra > 0 && q.NoExtra < q.Amount && (q.Enough || q.NoExtra < q.Max)) offer("hl.q_free", q.NoExtra);
        }

        // BCN sent straight to the federation is not a deposit: only its operators could send it back.
        bool IsFederation(string address)
        {
            return address == HlWallet.MainFederation || hid != null && hid.Params != null && address == hid.Params.FederationAddress;
        }

        void PrepareHidden(string mode, string to, long amount, string amountText, bool other)
        {
            var w = hid;
            int anon = Math.Max(6, S.Anonymity);
            ShowProgress(L.T("s.preparing"), L.T("hl.building"));
            HlPrepared p = null;
            Run(() =>
            {
                if (mode == "send" && !RxAddress.IsMatch(to)) p = w.PrepareSend(to, (ulong)amount);
                else if (mode == "send") p = w.PrepareOut(to, (ulong)amount);
                else if (mode == "out") p = w.PrepareOut(to, (ulong)amount);
                else { p = w.PrepareIn((ulong)amount, to); W.BuildCarrier(p, anon); }
            }, () => { if (hid == w) ReviewHidden(p, () => HiddenForm(mode, to, amountText, null, other)); else CloseModal(); },
            ex => HiddenForm(mode, to, amountText, HlError(ex), other));
        }

        void ReviewHidden(HlPrepared p, Action back)
        {
            WrapPanel bp;
            var sp = Dialog(L.T("s.confirm"), L.T("s.confirm_text"), out bp);
            bool dep = p.Kind == "in";
            Action<string, string, bool, bool> line = (k, v, mono, big) =>
            {
                var t = U.T(v, big ? 18 : 13, "Text", big);
                if (mono) { t.FontFamily = U.Mono; t.FlowDirection = FlowDirection.LeftToRight; }
                var x = U.V(2, U.T(k, 12, "Muted"), t);
                x.Margin = new Thickness(0, 12, 0, 0);
                sp.Children.Add(x);
            };
            line(L.T("tx.to"), p.To.Length > 0 ? p.To : L.T("hl.in_to"), p.To.Length > 0, false);
            line(L.T("s.amount"), HlFmt(p.Amount) + " BCN", false, false);
            line(L.T(dep ? "hl.bcn_fee" : "hl.relay_fee"), HlFmt(p.RelayFee) + " BCN", false, false);
            if (p.LayerFee > 0) line(L.T("hl.layer_fee"), HlFmt(p.LayerFee) + " BCN", false, false);
            line(L.T("s.total"), HlFmt(p.Total) + " BCN", false, true);
            string note = null;
            if (dep) note = L.F(p.PayOther ? "hl.pay_review" : "hl.in_review", HlFmt(p.Amount - p.LayerFee)) + (p.Room > 0 ? " " + L.F("hl.room", HlFmt(p.Room)) : "");
            else if (p.Kind == "out") note = L.F("hl.out_review", p.PegoutDepth) + (Chain.Test ? "" : " " + L.F("hl.payout_fee", Amount.Format(PayoutFee)));
            bool stranger = p.Kind == "out" && p.To != W.Info.FirstAddress;
            if (stranger) note += "\n\n" + L.F("hl.plain_note", p.PegoutDepth);
            if (note != null) sp.Children.Add(Para(note, "Muted", 14, 12));
            sp.Children.Add(WarnBox(p.PayOther ? "•  " + L.T("hl.pay_warn_irrev") + "\n•  " + L.T("hl.pay_warn_privacy") + (Chain.Test ? "" : "\n•  " + L.T("hl.pay_warn_beta"))
                : L.T(stranger ? "hl.pay_warn_irrev" : "hl.irrev_self")));
            var no = U.Btn(L.T("b.back"), "Secondary", (a, b) => back());
            no.Margin = new Thickness(0, 0, 10, 0);
            var w = hid;
            var go = U.Btn(L.T("s.send_now"), "Primary", (a, b) => ConfirmPayment(() =>
            {
                if (hid != w) { CloseModal(); return; }
                ShowProgress(L.T("s.sending"), L.T("s.sending_text"));
                Run(() => { if (dep) { w.RecheckIn(p); W.SendTx(p.BinaryTx, p.TxHash); } else w.Submit(p); }, () =>
                {
                    if (hid == w && dep) hidSent[p.TxHash] = p.Amount;
                    if (hid == w && p.Kind == "out") hidOut.Add(new HidOut { Amount = p.Amount, From = w.Top, Depth = p.PegoutDepth });
                    int age = w.Params.RingMinAge;
                    Info(L.T("s.sent"), dep ? p.PayOther ? L.T("hl.pay_sent") : L.T("hl.in_sent") + "\n\n" + L.F("hl.in_then", age, BlockMinutes(age)) : p.Kind == "out" ? L.F("hl.out_sent", p.PegoutDepth) : L.T("hl.sent"));
                    RenderHidden();
                    SyncHidden();
                }, ex =>
                {
                    // no answer from walletd, or from the relay after the transaction was handed to it: it may have gone
                    var we = ex as WebException;
                    bool unknown = ex is SendUnknownException || !dep && we != null && we.Status != WebExceptionStatus.ConnectFailure && we.Status != WebExceptionStatus.NameResolutionFailure;
                    if (unknown && !dep) { hidShowSpent = true; RenderHidden(); }       // the message tells to look for the coin marked "spent"
                    Error(unknown ? L.T(dep ? "s.send_unknown" : "hl.send_unknown") : L.T("s.send_failed") + "\n" + HlError(ex));
                });
            }), U.IcSend);
            bp.Children.Add(no); bp.Children.Add(go);
            sp.Children.Add(bp);
            ShowModal(sp, true, 600);
        }
    }
}
