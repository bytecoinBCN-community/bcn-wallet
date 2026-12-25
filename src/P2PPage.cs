using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Path = System.IO.Path;

namespace BcnWallet
{
    // "P2P exchange": what BCN P2P (the community exchange, a separate program) is, how a deal works, the switch that
    // lets it use this wallet (P2PLink), and the warnings. The wallet itself does not trade.
    public partial class MainWindow
    {
        readonly List<CheckBox> p2pSwitches = new List<CheckBox>();
        bool p2pSyncing;
        TextBlock p2pState, p2pApp;
        Border p2pStateBox;

        // "Allow BCN P2P": turning it on asks for the wallet password again; turning it off does not.
        // Every copy of the switch (Settings, P2P page) shows the same setting.
        CheckBox P2PSwitch(string title, string hint)
        {
            CheckBox sw = null;
            sw = U.Switch(title, hint, S.AllowP2P, v =>
            {
                if (p2pSyncing) return;
                if (!v) { SetAllowP2P(false); return; }
                SyncP2PSwitches(false);
                AskPassword(L.T("set.p2p"), L.T("set.p2p_pw"), pw =>
                {
                    if (pw != W.Password) { Error(L.T("err.207")); return; }
                    SetAllowP2P(true);
                });
            });
            p2pSwitches.Add(sw);
            return sw;
        }

        void SetAllowP2P(bool on)
        {
            S.AllowP2P = on; S.Save(); W.UpdateP2PLink();
            SyncP2PSwitches(on);
            RefreshP2P();
        }

        void SyncP2PSwitches(bool on)
        {
            p2pSyncing = true;
            foreach (var s in p2pSwitches) s.IsChecked = on;
            p2pSyncing = false;
        }

        Button p2pRun;      // "Download" while the program is not found
        FrameworkElement BuildP2P()
        {
            var sp = Page();
            sp.Children.Add(U.H1(L.T("nav.p2p")));
            var lead = U.T(L.T("p2p.lead"), 13, "Muted");
            lead.Margin = new Thickness(0, 8, 0, 0);
            sp.Children.Add(lead);

            // program + access
            var acc = new StackPanel();
            acc.Children.Add(U.H2(L.T("p2p.access")));
            p2pApp = U.T("", 13, "Text");
            p2pApp.Margin = new Thickness(0, 10, 0, 0);
            acc.Children.Add(p2pApp);
            var appBtns = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
            var run = p2pRun = U.Btn(L.T("p2p.run"), "Primary", (a, b) => RunP2P(), U.IcPlay);
            run.Margin = new Thickness(0, 0, 10, 8);
            var folder = U.Btn(L.T("p2p.where"), "Secondary", (a, b) => Info(L.T("p2p.where"), L.F("p2p.where_text", P2PCandidates()[0], P2PCandidates()[2])), U.IcFolder);
            folder.Margin = new Thickness(0, 0, 10, 8);
            appBtns.Children.Add(run); appBtns.Children.Add(folder);
            acc.Children.Add(appBtns);
            var sw = P2PSwitch(L.T("p2p.allow"), L.T("p2p.allow_hint"));
            sw.Margin = new Thickness(0, 10, 0, 0);
            acc.Children.Add(sw);
            p2pState = U.T("", 12, "Text");
            p2pStateBox = new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 14, 0, 0), Child = p2pState };
            acc.Children.Add(p2pStateBox);
            var accCard = U.Card(acc);

            // how a deal works
            var how = new StackPanel();
            how.Children.Add(U.H2(L.T("p2p.how")));
            for (int i = 1; i <= 5; i++)
            {
                var n = U.T(i.ToString(), 13, "Accent", true);
                n.Width = 22;
                var t = U.T(L.T("p2p.step" + i), 13, "Text");
                var row = U.Columns("auto", n, "1*", t);
                row.Margin = new Thickness(0, 10, 0, 0);
                how.Children.Add(row);
            }
            var tech = U.T(L.T("p2p.tech"), 11, "Muted");
            tech.Margin = new Thickness(0, 14, 0, 0);
            how.Children.Add(tech);
            var row1 = U.Columns("1*", accCard, 14, null, "1*", U.Card(how));
            row1.Margin = new Thickness(0, 20, 0, 0);
            sp.Children.Add(row1);

            // warnings
            var warn = new StackPanel();
            warn.Children.Add(U.H2(L.T("p2p.warn")));
            foreach (var k in new[] { "p2p.w_trial", "p2p.w_access", "p2p.w_order", "p2p.w_final", "p2p.w_fiat", "p2p.w_scam", "p2p.w_words", "p2p.w_rate", "p2p.w_arb" })
            {
                var t = U.T("•  " + L.T(k), 13, "Text");
                t.Margin = new Thickness(0, 10, 0, 0);
                warn.Children.Add(t);
            }
            var warnCard = U.Card(warn);
            warnCard.Margin = new Thickness(0, 14, 0, 0);
            sp.Children.Add(warnCard);
            RefreshP2P();
            return U.Scroll(sp);
        }

        void RefreshP2P()
        {
            if (p2pState == null) return;
            var exe = FindP2P();
            U.SetBtnText(p2pRun, L.T(exe != null ? "p2p.run" : "p2p.get"), exe != null ? U.IcPlay : U.IcDownload);
            p2pApp.Text = exe != null ? L.F("p2p.app_found", exe) : L.T("p2p.app_missing");
            bool open = W.IsOpen && W.Info != null;
            bool linked = S.AllowP2P && open && File.Exists(P2PLink.FilePath);
            if (linked) U.SetText(p2pState, L.F("p2p.state_on", Short(W.Info.FirstAddress)));
            else if (S.AllowP2P) p2pState.Text = L.T("p2p.state_wait");
            else p2pState.Text = L.T("p2p.state_off");
            p2pStateBox.SetResourceReference(Border.BackgroundProperty, linked ? "WarnBg" : "Input");
            p2pStateBox.SetResourceReference(Border.BorderBrushProperty, linked ? "Warn" : "Line");
        }

        static string[] P2PCandidates()
        {
            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            return new[] {
                Path.Combine(baseDir, "BCNP2P.exe"),
                Path.Combine(baseDir, "..", "BCNP2P", "BCNP2P.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "BCN P2P", "BCNP2P.exe") };
        }

        static string FindP2P()
        {
            foreach (var c in P2PCandidates()) { try { var f = Path.GetFullPath(c); if (File.Exists(f)) return f; } catch { } }
            return null;
        }

        void RunP2P()
        {
            var exe = FindP2P();
            if (exe == null) { U.OpenUrl(App.P2PUrl); return; }
            try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) }); }
            catch (Exception ex) { Error(ex.Message); }
        }
    }
}
