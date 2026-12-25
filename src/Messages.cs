using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace BcnWallet
{
    // Encrypted messages in BCN transactions: the list (received and sent), and the message part of the Send page.
    // walletd encrypts and decrypts; a message costs at least 100 BCN (walletd policy of the community core).
    public partial class MainWindow
    {
        const int MessageMax = 4096;                    // UTF-8 bytes
        const long MessageMinFee = 100 * Amount.Coin;

        // ---------------------------------------------------------------- reading
        readonly Dictionary<string, MsgItem> msgs = new Dictionary<string, MsgItem>();
        long msgNext = -1;      // older history starts here; 0 = all read, -1 = nothing read yet
        bool msgBusy;
        StackPanel msgList;
        TextBlock navMsgText;
        Button msgOlder;

        FrameworkElement BuildMessages()
        {
            var sp = Page();
            var write = U.Btn(L.T("msg.write"), "Primary", (a, b) => ComposeTo(""), U.IcChat);
            if (W.Info != null && W.Info.ViewOnly) write.IsEnabled = false;
            sp.Children.Add(U.Columns("1*", U.H1(L.T("msg.label")), "auto", write));
            var about = U.T(L.T("msg.about"), 13, "Muted");
            about.Margin = new Thickness(0, 10, 0, 0);
            sp.Children.Add(about);
            sp.Children.Add(WarnBox(L.T("msg.warn")));
            msgList = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            sp.Children.Add(msgList);
            msgOlder = U.Btn(L.T("msg.older"), "Secondary", (a, b) => LoadMessages(true));
            msgOlder.HorizontalAlignment = HorizontalAlignment.Left;
            msgOlder.Margin = new Thickness(0, 14, 0, 0);
            sp.Children.Add(msgOlder);
            RenderMessages();
            return U.Scroll(sp);
        }

        void ResetMessages() { msgs.Clear(); msgNext = -1; }

        // Reads the wallet's history in pages, newest first. The first call reads up to 5000 transactions, "older" goes on.
        void LoadMessages(bool older)
        {
            if (msgBusy || !W.IsOpen || msgNext == 0 && older) return;
            msgBusy = true;
            var file = W.File;
            long to = older && msgNext > 0 ? msgNext : uint.MaxValue;
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                var found = new List<MsgItem>();
                bool ok = true;
                try
                {
                    for (int page = 0; page < 10 && to > 0; page++)
                    {
                        var r = W.LoadOlder(to, 500);
                        found.AddRange(r.Item1.SelectMany(t => t.Messages));
                        to = r.Item2;
                    }
                }
                catch { ok = false; }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    msgBusy = false;
                    if (!W.IsOpen || W.File != file) return;
                    if (ok) msgNext = to;
                    AddMessages(found);
                    RenderMessages();
                }));
            });
        }

        // true when something changed (a new message, or one that got into a block)
        bool AddMessages(IEnumerable<MsgItem> items)
        {
            bool changed = false;
            foreach (var m in items)
            {
                MsgItem old;
                if (msgs.TryGetValue(m.Key, out old) && old.Height == m.Height) continue;
                msgs[m.Key] = m;
                changed = true;
            }
            return changed;
        }

        void OnMessages(Snapshot s)
        {
            if (msgNext < 0 && s.Synced) LoadMessages(false);
            if (AddMessages(s.Recent.SelectMany(t => t.Messages))) RenderMessages();
        }

        string SeenKey { get { return W.Info == null ? "" : Hash8(W.Info.FirstAddress); } }
        static string Hash8(string s)
        {
            using (var h = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(h.ComputeHash(Encoding.UTF8.GetBytes(s)), 0, 8).Replace("-", "").ToLowerInvariant();
        }
        long SeenTime() { long t; return S.MessagesSeen.TryGetValue(SeenKey, out t) ? t : 0; }

        void MarkMessagesRead()
        {
            long newest = msgs.Values.Where(m => m.Incoming).Select(m => m.Timestamp).DefaultIfEmpty(0).Max();
            if (newest > SeenTime()) { S.MessagesSeen[SeenKey] = newest; S.Save(); }
            UpdateMessageBadge();
        }

        void UpdateMessageBadge()
        {
            if (navMsgText == null) return;
            long seen = SeenTime();
            int n = msgs.Values.Count(m => m.Incoming && m.Timestamp > seen);
            navMsgText.Text = L.T("msg.label") + (n > 0 ? "  •  " + n : "");
        }

        // The reply address a sender may add at the end ("— <any short tag> bcn…", as the web wallet does). It proves nothing.
        static readonly Regex RxReply = new Regex("\n\n— [^\n]{1,40}? (bcn[1-9A-HJ-NP-Za-km-z]{90,110})\\s*$");
        static string ReplyAddress(string text) { var m = RxReply.Match(text); return m.Success ? m.Groups[1].Value : ""; }

        // Text from strangers: no control characters and no direction overrides, which could disguise it.
        static string CleanText(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s.Replace("\r\n", "\n"))
                if (c == '\n' || c == '\t' || !char.IsControl(c) && !(c >= '\u202A' && c <= '\u202E') && !(c >= '\u2066' && c <= '\u2069')) sb.Append(c);
            return sb.ToString();
        }
        static bool StartsRtl(string s)
        {
            foreach (char c in s) if (char.IsLetter(c)) return c >= '\u0590' && c <= '\u08FF' || c >= '\uFB1D' && c <= '\uFEFC';
            return false;
        }

        void RenderMessages()
        {
            if (msgList == null) return;
            UpdateMessageBadge();
            msgList.Children.Clear();
            msgOlder.Visibility = msgNext > 0 ? Visibility.Visible : Visibility.Collapsed;
            var list = msgs.Values.OrderByDescending(m => m.Height == 0).ThenByDescending(m => m.Height).ThenByDescending(m => m.Timestamp).Take(300).ToList();
            if (list.Count == 0)
            {
                var e = U.T(msgNext < 0 ? L.T("ov.empty_sync") : L.T("msg.none"), 13, "Muted");
                e.Margin = new Thickness(0, 14, 0, 0);
                msgList.Children.Add(e);
                return;
            }
            long seen = SeenTime();
            foreach (var m in list) msgList.Children.Add(MessageCard(m, m.Incoming && m.Timestamp > seen));
        }

        UIElement MessageCard(MsgItem m, bool fresh)
        {
            var amount = m.Amount > 0 ? " · " + (m.Incoming ? "+" : "") + Amount.Format(m.Amount) + " BCN" : "";
            var who = U.T(m.Incoming ? L.T("msg.in") + amount : L.T("msg.out") + " " + (ContactName(m.Address) ?? Short(m.Address)) + amount, 13, m.Incoming ? "Good" : "Muted", true);
            var when = U.T(m.Height == 0 ? L.T("tx.pool") : Date(m.Timestamp), 12, "Muted");
            var reply = m.Incoming ? ReplyAddress(m.Text) : "";
            var text = CleanText(reply.Length > 0 ? RxReply.Replace(m.Text, "") : m.Text);
            var body = new TextBox { Text = text, IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, TextWrapping = TextWrapping.Wrap, FontSize = 14,
                Margin = new Thickness(-2, 8, 0, 0), FlowDirection = StartsRtl(text) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight };
            body.SetResourceReference(Control.ForegroundProperty, "Text");
            AutomationProperties.SetName(body, L.T("msg.card_title"));
            var sp = U.V(0, U.Columns("1*", who, "auto", when), body);
            if (m.Incoming)
            {
                if (reply.Length > 0)
                {
                    var name = ContactName(reply);
                    var a = U.T(L.T("msg.reply_tag") + " " + (name != null ? name + " · " : "") + Short(reply), 12, "Muted");
                    a.VerticalAlignment = VerticalAlignment.Center;
                    a.ToolTip = reply;
                    var btn = U.Btn(L.T("msg.reply"), "Small", (x, y) => ComposeTo(reply), U.IcSend);
                    if (W.Info != null && W.Info.ViewOnly) btn.IsEnabled = false;
                    var foot = U.Columns("1*", a, "auto", btn);
                    foot.Margin = new Thickness(0, 10, 0, 0);
                    sp.Children.Add(foot);
                }
                else
                {
                    var n = U.T(L.T("msg.no_reply"), 12, "Muted");
                    n.Margin = new Thickness(0, 10, 0, 0);
                    sp.Children.Add(n);
                }
            }
            var card = U.Card(sp);
            card.Margin = new Thickness(0, 10, 0, 0);
            if (fresh) card.SetResourceReference(Border.BorderBrushProperty, "Accent");
            return card;
        }

        // ---------------------------------------------------------------- writing (part of the Send page)
        TextBox sendMsg;
        CheckBox sendReply;
        TextBlock sendMsgState;

        UIElement MessageFields()
        {
            sendMsg = new TextBox { Style = U.St("Field"), Height = 96, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, VerticalContentAlignment = VerticalAlignment.Top,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(10, 8, 10, 8), FontFamily = FontFamily, FlowDirection = FlowDirection };
            AutomationProperties.SetName(sendMsg, L.T("msg.card_title"));
            sendMsgState = U.T("", 11, "Muted");
            sendMsgState.Margin = new Thickness(0, 5, 0, 0);
            sendReply = new CheckBox { Style = U.St("Switch"), Margin = new Thickness(0, 10, 0, 0), Content = U.T(L.T("msg.reply_addr"), 13, "Text"), IsChecked = S.MessageReply, Visibility = Visibility.Collapsed };
            AutomationProperties.SetName(sendReply, L.T("msg.reply_addr"));
            RoutedEventHandler toggled = (a, b) => { S.MessageReply = sendReply.IsChecked == true; S.Save(); UpdateMessageState(); };
            sendReply.Checked += toggled; sendReply.Unchecked += toggled;
            sendMsg.TextChanged += (a, b) => UpdateMessageState();
            UpdateMessageState();
            var sp = U.Labeled(L.T("msg.card_title"), sendMsg);
            sp.Children.Add(sendMsgState);
            sp.Children.Add(sendReply);
            return sp;
        }

        // The text that goes into the transaction, with the reply address when asked for; "" = no message.
        string OutgoingMessage()
        {
            var t = sendMsg.Text.Replace("\r\n", "\n").Trim();
            if (t.Length == 0) return "";
            return sendReply.IsChecked == true && W.Info != null ? t + "\n\n— " + L.T("msg.reply_tag") + " " + W.Info.FirstAddress : t;
        }

        void UpdateMessageState()
        {
            var m = OutgoingMessage();
            int n = Encoding.UTF8.GetByteCount(m);
            sendReply.Visibility = m.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            U.SetText(sendMsgState, m.Length == 0 ? L.T("msg.amount_hint") : n + " / " + MessageMax + " · " + L.T("msg.fee_hint"));
            sendMsgState.SetResourceReference(TextBlock.ForegroundProperty, n > MessageMax ? "Bad" : "Muted");
        }

        void ComposeTo(string address)
        {
            Go(PgSend);
            if (address.Length > 0) sendAddr.Text = address;
            Dispatcher.BeginInvoke(new Action(() => { sendMsg.BringIntoView(); (address.Length > 0 ? sendMsg : sendAddr).Focus(); }), System.Windows.Threading.DispatcherPriority.Input);
        }
    }
}
