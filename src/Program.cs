// SaltLauncher — a small dark desktop-corner monitor for the basalt inference engine.
// Starts `basalt.exe serve <model> ...` with selectable options (Advanced window),
// launches Claude Code against it, and keeps a dashboard in the corner: hero decode
// t/s figure, throughput sparkline, status/slot/uptime lines, used tokens, the last
// request's context usage against the configured window, and its prefill rate. One
// muted footer line mirrors the newest server line; errors surface only on an
// unexpected exit.
//
// Built for the .NET Framework C# 5 compiler (csc.exe, no SDK needed):
//   build.bat   (compiles SaltLauncher.exe and SaltLauncher-selftest.exe)
//
// Run `SaltLauncher-selftest.exe` (or `SaltLauncher.exe --selftest`) to parse the
// known basalt log lines and write the result to selftest.txt beside the exe.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace SaltLauncher
{
    internal enum LineKind { Done, Live, Read, Chunk, Request, Thinking, Ready, Network, Warning, Other }

    internal sealed class LiveSlot
    {
        public string Slot;
        public int Generated;
        public int MaxTokens;
        public bool HasRate;
        public double Rate;
    }

    internal sealed class ParsedLine
    {
        public LineKind Kind;
        public string Slot;

        // done line
        public int PromptTokens;
        public int CachedTokens;
        public bool HasReadTime;
        public double ReadSeconds;
        public bool HasPrefill;
        public double PrefillTps;
        public int Generated;
        public bool HasDecode;
        public double DecodeTps;
        public bool HasAcc;
        public int AccPct;
        public bool HasDl;
        public double Dl;
        public bool HasTtft;
        public double TtftS;
        public string EndReason;
        public bool HasHit;
        public double HitPct;
        public bool HasPcie;
        public double PciePct;

        // live line
        public List<LiveSlot> LiveSlots;
        public bool HasTotal;
        public double TotalTps;

        // read/progress line
        public int ReadPos;
        public bool HasReadTotal;
        public int ReadTotal;
        public bool HasReadRate;
        public double ReadRate;
        public double ElapsedS;

        // PP/PL chunk line
        public string ChunkKind;
        public long ChunkPos;
        public long ChunkTotal;
        public double ChunkMs;
        public double ChunkTps;

        // request line (--request-lines)
        public int ReqPrompt;
        public int ReqCached;
        public int ReqOutput;
        public double ReqPromptMs;
        public double ReqTotalMs;
        public double ReqPrefillTps;
        public double ReqDecodeTps;

        // ready / network / warning lines
        public string Url;
        public string StatsUrl;
        public string WarningText;
    }

    /// <summary>Parses the lines basalt's server prints on stdout.</summary>
    internal static class BasaltLog
    {
        // [server] s1 done  pp=871/0c 0.2s 3684t/s  tg=268 308.2t/s acc=66% dl=2.6  ttft=0.3s  end=stop  hit=94.1%  pcie=0.0%
        // (read time and prefill rate are optional; the tail fields may be truncated)
        static readonly Regex ReDone = new Regex(
            @"^\[server\]\s+(?<slot>s\w+)\s+done\s+pp=(?<pp>\d+)/(?<cached>\d+)c?(?:\s+(?<rt>\d+(?:\.\d+)?)s)?(?:\s+(?<pf>\d+)t/s)?\s*tg=(?<tg>\d+)(?:\s+(?<dec>\d+(?:\.\d+)?)t/s)?",
            RegexOptions.Compiled);
        static readonly Regex ReAcc = new Regex(@"acc=(?<v>\d+)%", RegexOptions.Compiled);
        static readonly Regex ReDl = new Regex(@"dl=(?<v>\d+(?:\.\d+)?)", RegexOptions.Compiled);
        static readonly Regex ReTtft = new Regex(@"ttft=(?<v>\d+(?:\.\d+)?)s", RegexOptions.Compiled);
        static readonly Regex ReEnd = new Regex(@"end=(?<v>\S+)", RegexOptions.Compiled);
        static readonly Regex ReHit = new Regex(@"hit=(?<v>\d+(?:\.\d+)?)%", RegexOptions.Compiled);
        static readonly Regex RePcie = new Regex(@"pcie=(?<v>\d+(?:\.\d+)?)%", RegexOptions.Compiled);

        // [server] live | s1 tg=314/32000 312.0t/s | total 312t/s
        static readonly Regex ReLive = new Regex(@"^\[server\]\s+live\s*\|\s*(?<body>.+?)\s*$", RegexOptions.Compiled);
        static readonly Regex ReLiveSlot = new Regex(
            @"^(?<slot>s\w+)\s+tg=(?<g>\d+)/(?<m>\d+)(?:\s+(?<r>\d+(?:\.\d+)?)t/s)?$", RegexOptions.Compiled);
        static readonly Regex ReLiveTotal = new Regex(@"^total\s+(?<t>\d+(?:\.\d+)?)t/s$", RegexOptions.Compiled);

        // [server] s1 read  pp=100/1000 2000t/s 3s   (speed and totals optional)
        static readonly Regex ReRead = new Regex(
            @"^\[server\]\s+(?:(?<slot>s\w+)\s+)?read\s+pp=(?<pos>\d+)(?:/(?<total>\d+))?(?:\s+(?<rate>\d+)t/s)?\s+(?<elapsed>\d+)s\s*$",
            RegexOptions.Compiled);

        // PP/PL <position> <total> <ms> <tok/s>
        static readonly Regex ReChunk = new Regex(
            @"^(?<kind>PP|PL)\s+(?<pos>\d+)\s+(?<total>\d+)\s+(?<ms>\d+(?:\.\d+)?)\s+(?<tps>\d+(?:\.\d+)?)\s*$",
            RegexOptions.Compiled);

        // [server] request prompt 100 cached 20 output 50 prompt_read 500 ms total 1500 ms prefill 200.0 tok/s decode 300.0 tok/s
        static readonly Regex ReRequest = new Regex(
            @"^\[server\]\s+request prompt (?<p>\d+) cached (?<c>\d+) output (?<o>\d+) prompt_read (?<pms>\d+) ms total (?<tms>\d+) ms prefill (?<pf>\d+(?:\.\d+)?) tok/s decode (?<dec>\d+(?:\.\d+)?) tok/s\s*$",
            RegexOptions.Compiled);

        // [server] thinking budget 23984 tokens, output cap 32000 (answer-room auto)
        static readonly Regex ReThinking = new Regex(
            @"^\[server\]\s+thinking budget (?<b>\d+) tokens, output cap (?<cap>\d+)", RegexOptions.Compiled);

        // [server] ready    http://127.0.0.1:8080/v1  openai+anthropic  stats http://127.0.0.1:8080/ [ api-key=on]
        static readonly Regex ReReady = new Regex(
            @"^\[server\]\s+ready\s+(?<url>http://\S+)(?<rest>.*)$", RegexOptions.Compiled);
        static readonly Regex ReStats = new Regex(@"stats\s+(?<url>http://\S+)", RegexOptions.Compiled);

        // [server] network  http://192.168.1.5:8080/v1   (or [server] network  port=8080)
        static readonly Regex ReNetwork = new Regex(
            @"^\[server\]\s+network\s+(?<url>http://\S+|port=\d+)", RegexOptions.Compiled);

        // [server] warning  no api key, open to the network (--api-key KEY)
        static readonly Regex ReWarning = new Regex(@"^\[server\]\s+warning\s+(?<text>.*)$", RegexOptions.Compiled);

        static readonly Regex ReError = new Regex(
            @"(?i)(traceback|\berror\b|\bfailed\b|fatal|exception|refus)", RegexOptions.Compiled);

        static readonly Regex ReAnsi = new Regex(@"\x1B\[[0-9;]*[A-Za-z]", RegexOptions.Compiled);

        public static string StripAnsi(string line)
        {
            return line == null ? null : ReAnsi.Replace(line, "");
        }

        public static bool IsErrorLine(string line)
        {
            return line != null && ReError.IsMatch(line);
        }

        static bool D(string s, out double v)
        {
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);
        }

        static bool I(string s, out int v)
        {
            return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v);
        }

        public static ParsedLine Parse(string line)
        {
            if (line == null) return null;
            line = StripAnsi(line).TrimEnd('\r', '\n');
            if (line.Length == 0) return null;
            var p = new ParsedLine();

            Match m = ReDone.Match(line);
            if (m.Success)
            {
                p.Kind = LineKind.Done;
                p.Slot = m.Groups["slot"].Value;
                I(m.Groups["pp"].Value, out p.PromptTokens);
                I(m.Groups["cached"].Value, out p.CachedTokens);
                double d;
                if (m.Groups["rt"].Success && D(m.Groups["rt"].Value, out d)) { p.HasReadTime = true; p.ReadSeconds = d; }
                int iv;
                if (m.Groups["pf"].Success && I(m.Groups["pf"].Value, out iv)) { p.HasPrefill = true; p.PrefillTps = iv; }
                I(m.Groups["tg"].Value, out p.Generated);
                if (m.Groups["dec"].Success && D(m.Groups["dec"].Value, out d)) { p.HasDecode = true; p.DecodeTps = d; }

                m = ReAcc.Match(line);
                if (m.Success && I(m.Groups["v"].Value, out iv)) { p.HasAcc = true; p.AccPct = iv; }
                m = ReDl.Match(line);
                if (m.Success && D(m.Groups["v"].Value, out d)) { p.HasDl = true; p.Dl = d; }
                m = ReTtft.Match(line);
                if (m.Success && D(m.Groups["v"].Value, out d)) { p.HasTtft = true; p.TtftS = d; }
                m = ReEnd.Match(line);
                if (m.Success) p.EndReason = m.Groups["v"].Value;
                m = ReHit.Match(line);
                if (m.Success && D(m.Groups["v"].Value, out d)) { p.HasHit = true; p.HitPct = d; }
                m = RePcie.Match(line);
                if (m.Success && D(m.Groups["v"].Value, out d)) { p.HasPcie = true; p.PciePct = d; }
                return p;
            }

            m = ReLive.Match(line);
            if (m.Success)
            {
                p.Kind = LineKind.Live;
                p.LiveSlots = new List<LiveSlot>();
                foreach (string part in m.Groups["body"].Value.Split('|'))
                {
                    string seg = part.Trim();
                    if (seg.Length == 0) continue;
                    Match t = ReLiveTotal.Match(seg);
                    if (t.Success)
                    {
                        double tv;
                        if (D(t.Groups["t"].Value, out tv)) { p.HasTotal = true; p.TotalTps = tv; }
                        continue;
                    }
                    Match s = ReLiveSlot.Match(seg);
                    if (s.Success)
                    {
                        var ls = new LiveSlot();
                        ls.Slot = s.Groups["slot"].Value;
                        I(s.Groups["g"].Value, out ls.Generated);
                        I(s.Groups["m"].Value, out ls.MaxTokens);
                        double r;
                        if (s.Groups["r"].Success && D(s.Groups["r"].Value, out r)) { ls.HasRate = true; ls.Rate = r; }
                        p.LiveSlots.Add(ls);
                    }
                }
                if (p.LiveSlots.Count > 0 || p.HasTotal) return p;
                p.Kind = LineKind.Other;
                return p;
            }

            m = ReRead.Match(line);
            if (m.Success)
            {
                p.Kind = LineKind.Read;
                if (m.Groups["slot"].Success) p.Slot = m.Groups["slot"].Value;
                I(m.Groups["pos"].Value, out p.ReadPos);
                int tv;
                if (m.Groups["total"].Success && I(m.Groups["total"].Value, out tv)) { p.HasReadTotal = true; p.ReadTotal = tv; }
                double r;
                if (m.Groups["rate"].Success && D(m.Groups["rate"].Value, out r)) { p.HasReadRate = true; p.ReadRate = r; }
                D(m.Groups["elapsed"].Value, out p.ElapsedS);
                return p;
            }

            m = ReChunk.Match(line);
            if (m.Success)
            {
                p.Kind = LineKind.Chunk;
                p.ChunkKind = m.Groups["kind"].Value;
                long pos, total;
                long.TryParse(m.Groups["pos"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out pos);
                long.TryParse(m.Groups["total"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out total);
                p.ChunkPos = pos;
                p.ChunkTotal = total;
                D(m.Groups["ms"].Value, out p.ChunkMs);
                D(m.Groups["tps"].Value, out p.ChunkTps);
                return p;
            }

            m = ReRequest.Match(line);
            if (m.Success)
            {
                p.Kind = LineKind.Request;
                I(m.Groups["p"].Value, out p.ReqPrompt);
                I(m.Groups["c"].Value, out p.ReqCached);
                I(m.Groups["o"].Value, out p.ReqOutput);
                D(m.Groups["pms"].Value, out p.ReqPromptMs);
                D(m.Groups["tms"].Value, out p.ReqTotalMs);
                D(m.Groups["pf"].Value, out p.ReqPrefillTps);
                D(m.Groups["dec"].Value, out p.ReqDecodeTps);
                return p;
            }

            m = ReReady.Match(line);
            if (m.Success)
            {
                p.Kind = LineKind.Ready;
                p.Url = m.Groups["url"].Value;
                Match s = ReStats.Match(m.Groups["rest"].Value);
                if (s.Success) p.StatsUrl = s.Groups["url"].Value;
                return p;
            }

            m = ReNetwork.Match(line);
            if (m.Success)
            {
                p.Kind = LineKind.Network;
                string u = m.Groups["url"].Value;
                p.Url = u.StartsWith("http", StringComparison.Ordinal) ? u : null;
                return p;
            }

            m = ReWarning.Match(line);
            if (m.Success)
            {
                p.Kind = LineKind.Warning;
                p.WarningText = m.Groups["text"].Value;
                return p;
            }

            m = ReThinking.Match(line);
            if (m.Success)
            {
                p.Kind = LineKind.Thinking;
                return p;
            }

            p.Kind = LineKind.Other;
            return p;
        }
    }

    internal static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // Offline layout check: `--render out.png` draws the main window into a
            // PNG without showing it, so spacing and clipping can be inspected
            // without opening a window or touching a running instance.
            if (args.Length > 1 && (args[0] == "--render" || args[0] == "/render"))
            {
                RenderMode(args[1]);
                return;
            }
            // SaltLauncher-selftest.exe runs the parser test with no arguments (see
            // header comment); SaltLauncher.exe needs the --selftest flag. Without
            // the name check, a bare selftest exe silently opens the GUI instead.
            string exe = AppDomain.CurrentDomain.FriendlyName.ToLowerInvariant();
            if ((args.Length > 0 && (args[0] == "--selftest" || args[0] == "/selftest"))
                || exe.Contains("selftest"))
            {
                SelfTest.Run();
                return;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Fonts.EnsureLoaded();
            Application.Run(new MainForm());
        }

        /// <summary>Draws the main window into a PNG without showing it, and dumps
        /// every control's bounds so clipping and spacing can be measured offline.</summary>
        static void RenderMode(string path)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Fonts.EnsureLoaded();
            using (var f = new MainForm())
            {
                IntPtr ignored = f.Handle; // force handle creation and the first layout pass
                Console.WriteLine("client " + f.ClientSize + " dpi=" + GetDpiForWindow(f.Handle));
                Console.WriteLine("measure PREFILL@8.5=" + TextRenderer.MeasureText("PREFILL", Ui.SectionCap)
                    + " usedtokens@8.5=" + TextRenderer.MeasureText("used tokens", Ui.FieldCap)
                    + " startbasalt@9=" + TextRenderer.MeasureText("Start basalt", new Font(Fonts.SansMed, 9f))
                    + " hero48=" + TextRenderer.MeasureText("357.8", new Font(Fonts.MonoMed, 48f)));
                DumpBounds(f, 0);
                Rectangle rc = new Rectangle(0, 0, f.ClientSize.Width, f.ClientSize.Height);
                using (var bmp = new Bitmap(rc.Width, rc.Height))
                {
                    f.DrawToBitmap(bmp, rc);
                    bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                }
                Console.WriteLine("rendered " + path);
            }
        }

        static void DumpBounds(Control c, int depth)
        {
            string extra = "";
            var t = c as TrackedLabel;
            if (t != null)
                extra = "  \"" + t.Text + "\" drawn=" + Math.Round(t.DrawnWidth, 1)
                    + " font=" + t.Font.FontFamily.Name + "@" + t.Font.SizeInPoints;
            var b = c as RoundedButton;
            if (b != null)
                extra = "  font=" + b.Font.FontFamily.Name + "@" + b.Font.SizeInPoints
                    + " pref=" + b.PreferredSize;
            Console.WriteLine(new string(' ', depth * 2) + c.GetType().Name + " " + c.Bounds + extra);
            foreach (Control ch in c.Controls) DumpBounds(ch, depth + 1);
        }

        [DllImport("user32.dll")]
        static extern uint GetDpiForWindow(IntPtr hWnd);
    }

    /// <summary>Parses the known basalt stdout lines and writes PASS/FAIL to selftest.txt.</summary>
    internal static class SelfTest
    {
        static int _failures;
        static readonly StringBuilder Sb = new StringBuilder();

        static void Check(string name, bool ok)
        {
            if (!ok) _failures++;
            Sb.AppendLine((ok ? "PASS  " : "FAIL  ") + name);
        }

        static bool Near(double a, double b) { return Math.Abs(a - b) < 1e-6; }

        public static void Run()
        {
            string[] samples =
            {
                "[server] s1 done  pp=871/0c 0.2s 3684t/s  tg=268 308.2t/s acc=66% dl=2.6  ttft=0.3s  end=stop  hit=94.1%  pcie=0.0%",
                "[server] live | s1 tg=314/32000 312.0t/s | total 312t/s",
                "[server] s1 done  pp=13965/0c 0.9s 15934t/s  tg=648 309.4t/s acc=65% dl=2.5  ttft=2.0s  end=stop  hit=96.2%  pcie=0.0%",
                "[server] live | s1 tg=1/64 | total 0t/s",
                "[server] s1 done  pp=31414/0c 1.7s 18283t/s  tg=7 416.7t/s acc=100% dl=3.5  ttft=1.7s  end=stop  hit=84.9%  pcie=0.0%",
                "[server] s1 done  pp=31452/31148c 0.2s  tg=7 290.9t/s acc=50% dl=2.3  ttft=0.2s  end=stop  hit=88.2%  pcie=0.0%",
                "[server] thinking budget 23984 tokens, output cap 32000 (answer-room auto)",
                "[server] s1 done  pp=14747/0c 1.0s 15318t/s  tg=159 333.8t/s acc=68% dl=2",
            };

            // sample 1: full done line
            var p = BasaltLog.Parse(samples[0]);
            Check("done: kind", p != null && p.Kind == LineKind.Done);
            Check("done: slot s1", p.Slot == "s1");
            Check("done: pp=871", p.PromptTokens == 871);
            Check("done: cached=0", p.CachedTokens == 0);
            Check("done: read time 0.2s", p.HasReadTime && Near(p.ReadSeconds, 0.2));
            Check("done: prefill 3684", p.HasPrefill && Near(p.PrefillTps, 3684));
            Check("done: tg=268", p.Generated == 268);
            Check("done: decode 308.2", p.HasDecode && Near(p.DecodeTps, 308.2));
            Check("done: acc=66", p.HasAcc && p.AccPct == 66);
            Check("done: dl=2.6", p.HasDl && Near(p.Dl, 2.6));
            Check("done: ttft=0.3", p.HasTtft && Near(p.TtftS, 0.3));
            Check("done: end=stop", p.EndReason == "stop");
            Check("done: hit=94.1", p.HasHit && Near(p.HitPct, 94.1));
            Check("done: pcie=0.0", p.HasPcie && Near(p.PciePct, 0.0));

            // sample 2: live line with rate and total
            p = BasaltLog.Parse(samples[1]);
            Check("live: kind", p != null && p.Kind == LineKind.Live);
            Check("live: one slot", p.LiveSlots != null && p.LiveSlots.Count == 1);
            Check("live: slot s1", p.LiveSlots[0].Slot == "s1");
            Check("live: tg 314/32000", p.LiveSlots[0].Generated == 314 && p.LiveSlots[0].MaxTokens == 32000);
            Check("live: rate 312.0", p.LiveSlots[0].HasRate && Near(p.LiveSlots[0].Rate, 312.0));
            Check("live: total 312", p.HasTotal && Near(p.TotalTps, 312));

            // sample 3: big prefill
            p = BasaltLog.Parse(samples[2]);
            Check("done2: prefill 15934", p.HasPrefill && Near(p.PrefillTps, 15934));
            Check("done2: decode 309.4", p.HasDecode && Near(p.DecodeTps, 309.4));

            // sample 4: live line just started, no per-slot rate, total 0
            p = BasaltLog.Parse(samples[3]);
            Check("live2: kind", p != null && p.Kind == LineKind.Live);
            Check("live2: tg 1/64", p.LiveSlots[0].Generated == 1 && p.LiveSlots[0].MaxTokens == 64);
            Check("live2: no slot rate", !p.LiveSlots[0].HasRate);
            Check("live2: total 0", p.HasTotal && Near(p.TotalTps, 0));

            // sample 5: short output, high rate
            p = BasaltLog.Parse(samples[4]);
            Check("done3: tg=7", p.Generated == 7);
            Check("done3: decode 416.7", p.HasDecode && Near(p.DecodeTps, 416.7));
            Check("done3: acc=100", p.HasAcc && p.AccPct == 100);

            // sample 6: mostly cached prompt, no prefill rate
            p = BasaltLog.Parse(samples[5]);
            Check("done4: pp=31452", p.PromptTokens == 31452);
            Check("done4: cached=31148", p.CachedTokens == 31148);
            Check("done4: read time 0.2", p.HasReadTime && Near(p.ReadSeconds, 0.2));
            Check("done4: no prefill rate", !p.HasPrefill);
            Check("done4: decode 290.9", p.HasDecode && Near(p.DecodeTps, 290.9));

            // sample 7: thinking budget
            p = BasaltLog.Parse(samples[6]);
            Check("thinking: kind", p != null && p.Kind == LineKind.Thinking);

            // sample 8: truncated tail
            p = BasaltLog.Parse(samples[7]);
            Check("done5: tg=159", p.Generated == 159);
            Check("done5: decode 333.8", p.HasDecode && Near(p.DecodeTps, 333.8));
            Check("done5: acc=68", p.HasAcc && p.AccPct == 68);

            // synthetic lines from serve/service.py, serve/engine/process.py, serve/server.py
            p = BasaltLog.Parse("[server] s1 read  pp=100/1000 2000t/s 3s");
            Check("read: kind", p != null && p.Kind == LineKind.Read);
            Check("read: pos 100/1000", p.ReadPos == 100 && p.HasReadTotal && p.ReadTotal == 1000);
            Check("read: rate 2000", p.HasReadRate && Near(p.ReadRate, 2000));
            Check("read: elapsed 3s", Near(p.ElapsedS, 3));

            p = BasaltLog.Parse("[server] read  pp=250 2s");
            Check("read2: no slot, no total, no rate",
                p != null && p.Kind == LineKind.Read && p.Slot == null && p.ReadPos == 250
                && !p.HasReadTotal && !p.HasReadRate && Near(p.ElapsedS, 2));

            p = BasaltLog.Parse("PL 500 1000 12.5 40.25");
            Check("chunk: PL", p != null && p.Kind == LineKind.Chunk && p.ChunkKind == "PL"
                && p.ChunkPos == 500 && p.ChunkTotal == 1000 && Near(p.ChunkMs, 12.5) && Near(p.ChunkTps, 40.25));

            p = BasaltLog.Parse("[server] request prompt 100 cached 20 output 50 prompt_read 500 ms total 1500 ms prefill 200.0 tok/s decode 300.0 tok/s");
            Check("request: kind", p != null && p.Kind == LineKind.Request);
            Check("request: fields", p.ReqPrompt == 100 && p.ReqCached == 20 && p.ReqOutput == 50
                && Near(p.ReqPromptMs, 500) && Near(p.ReqTotalMs, 1500)
                && Near(p.ReqPrefillTps, 200.0) && Near(p.ReqDecodeTps, 300.0));

            // startup lines (serve/server.py, tagged() pads the label to 8 columns)
            p = BasaltLog.Parse("[server] ready    http://127.0.0.1:8080/v1  openai+anthropic  stats http://127.0.0.1:8080/");
            Check("ready: kind", p != null && p.Kind == LineKind.Ready);
            Check("ready: api url", p.Url == "http://127.0.0.1:8080/v1");
            Check("ready: stats url", p.StatsUrl == "http://127.0.0.1:8080/");

            p = BasaltLog.Parse("[server] ready    http://0.0.0.0:8080/v1  openai+anthropic  stats http://0.0.0.0:8080/ api-key=on");
            Check("ready2: api-key variant", p != null && p.Kind == LineKind.Ready
                && p.Url == "http://0.0.0.0:8080/v1" && p.StatsUrl == "http://0.0.0.0:8080/");

            p = BasaltLog.Parse("[server] network  http://192.168.1.5:8080/v1");
            Check("network: url", p != null && p.Kind == LineKind.Network && p.Url == "http://192.168.1.5:8080/v1");

            p = BasaltLog.Parse("[server] network  port=8080");
            Check("network2: no url", p != null && p.Kind == LineKind.Network && p.Url == null);

            p = BasaltLog.Parse("[server] warning  no api key, open to the network (--api-key KEY)");
            Check("warning: kind+text", p != null && p.Kind == LineKind.Warning
                && p.WarningText == "no api key, open to the network (--api-key KEY)");

            // ANSI stripping
            p = BasaltLog.Parse("\x1B[32m[server]\x1B[0m s1 done  pp=10/0c 1.0s 100t/s  tg=5 50.0t/s acc=10% dl=1.0  ttft=0.1s  end=stop  hit=1.0%  pcie=0.0%");
            Check("ansi: stripped and parsed", p != null && p.Kind == LineKind.Done && p.Generated == 5
                && Near(p.DecodeTps, 50.0));

            p = BasaltLog.Parse("some unrelated line");
            Check("other: kind", p != null && p.Kind == LineKind.Other);

            Check("error: detects traceback", BasaltLog.IsErrorLine("Traceback (most recent call last):"));
            Check("error: clean line", !BasaltLog.IsErrorLine(samples[0]));

            // compact token formatter (the context figure)
            Check("fmt: 871", Ui.K(871) == "871");
            Check("fmt: 999", Ui.K(999) == "999");
            Check("fmt: 8710", Ui.K(8710) == "8.7k");
            Check("fmt: 12000", Ui.K(12000) == "12k");
            Check("fmt: 153600", Ui.K(153600) == "153.6k");
            Check("fmt: 31452", Ui.K(31452) == "31.5k");

            Sb.AppendLine();
            Sb.AppendLine(_failures == 0 ? "ALL TESTS PASSED" : _failures + " TEST(S) FAILED");
            string path = Path.Combine(AppDir(), "selftest.txt");
            try { File.WriteAllText(path, Sb.ToString()); } catch { }
            Environment.Exit(_failures == 0 ? 0 : 1);
        }

        static string AppDir()
        {
            return Path.GetDirectoryName(Application.ExecutablePath) ?? ".";
        }
    }

    // ---------- dark dashboard theme ----------

    /// <summary>Palette validated against the dark surface #191919 (dataviz skill):
    /// one series/accent hue, fixed status steps, recessive chrome inks. Text never
    /// wears the series color; status words always ship with their color.</summary>
    internal static class Theme
    {
        public static readonly Color Bg = Color.FromArgb(25, 25, 25);        // #191919 surface
        public static readonly Color Field = Color.FromArgb(35, 35, 35);     // inputs, one step up
        public static readonly Color Hairline = Color.FromArgb(48, 48, 48);  // #303030 gridlines
        public static readonly Color Baseline = Color.FromArgb(71, 71, 71);  // #474747 axis
        public static readonly Color Text = Color.FromArgb(239, 239, 239);   // #efefef primary ink
        public static readonly Color Muted = Color.FromArgb(156, 156, 156);  // #9c9c9c secondary ink
        public static readonly Color Cream = Color.FromArgb(240, 216, 168);  // #f0d8a8 hero figure ink
        public static readonly Color Orange = Color.FromArgb(231, 102, 36);  // #e76624 series/accent
        public static readonly Color Green = Color.FromArgb(10, 172, 35);    // #0aac23 status good
        public static readonly Color Amber = Color.FromArgb(251, 179, 21);   // #fbb315 status warning
        public static readonly Color Red = Color.FromArgb(220, 60, 61);      // #dc3c3d status critical
        public static readonly Color SlotInk = Color.FromArgb(122, 152, 176); // #7a98b0 slot · busy line
        public static readonly Color BtnBorder = Color.FromArgb(79, 79, 79);  // #4f4f4f neutral button edge
        public static readonly Color FieldFocus = Color.FromArgb(112, 112, 112); // focused/hover field edge
    }

    /// <summary>Live figures for the top usage meters. CPU and RAM come from two
    /// kernel32 calls on the UI thread (one syscall each, once a second); GPU and
    /// VRAM come from nvidia-smi on a background thread at the same once-a-second
    /// cadence — a spawn per second is cheap, and the pills ease their fills
    /// toward each new reading, so the strip breathes between samples instead of
    /// snapping. Windows has no vendor-neutral one-call GPU API, and basalt is
    /// CUDA-only, so an NVIDIA-only source is honest here: any other machine
    /// simply shows "—".</summary>
    internal static class SysInfo
    {
        public static double? CpuPercent;    // null until the second sample
        public static double? RamPercent;
        public static double? GpuPercent;    // null when nvidia-smi is absent or failing
        public static double? VramPercent;

        static long _prevCpuTotal;   // kernel + user; Windows counts idle inside kernel
        static long _prevIdle;
        static System.Threading.Thread _gpuThread;
        static volatile bool _gpuStop;

        [StructLayout(LayoutKind.Sequential)]
        struct MemoryStatusEx
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll")]
        static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

        [DllImport("kernel32.dll")]
        static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

        /// <summary>Called from the 1s UI tick; both figures are one syscall each.</summary>
        public static void SampleCpuRam()
        {
            long idle, kernel, user;
            if (GetSystemTimes(out idle, out kernel, out user))
            {
                long total = kernel + user;
                if (_prevCpuTotal > 0)
                {
                    long dTotal = total - _prevCpuTotal;
                    long dIdle = idle - _prevIdle;
                    if (dTotal > 0) CpuPercent = 100.0 * (dTotal - dIdle) / dTotal;
                }
                _prevCpuTotal = total;
                _prevIdle = idle;
            }

            var msi = new MemoryStatusEx();
            msi.dwLength = (uint)Marshal.SizeOf(typeof(MemoryStatusEx));
            if (GlobalMemoryStatusEx(ref msi) && msi.ullTotalPhys > 0)
                RamPercent = 100.0 * (msi.ullTotalPhys - msi.ullAvailPhys) / msi.ullTotalPhys;
        }

        public static void StartGpuPoll()
        {
            _gpuStop = false;
            _gpuThread = new System.Threading.Thread(GpuLoop);
            _gpuThread.IsBackground = true;
            _gpuThread.Start();
        }

        public static void StopGpuPoll() { _gpuStop = true; }

        static void GpuLoop()
        {
            while (!_gpuStop)
            {
                try
                {
                    var psi = new ProcessStartInfo("nvidia-smi",
                        "--query-gpu=utilization.gpu,memory.used,memory.total --format=csv,noheader,nounits")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                    };
                    using (var p = Process.Start(psi))
                    {
                        if (!p.WaitForExit(8000))
                        {
                            // a wedged driver call must not stall the loop forever
                            try { p.Kill(); } catch { }
                            GpuPercent = null;
                            VramPercent = null;
                        }
                        else
                        {
                            ParseGpu(p.StandardOutput.ReadToEnd());
                        }
                    }
                }
                catch
                {
                    GpuPercent = null;
                    VramPercent = null;
                }
                // 1s cadence, slept in slices so StopGpuPoll ends the loop promptly
                for (int i = 0; i < 10 && !_gpuStop; i++) System.Threading.Thread.Sleep(100);
            }
        }

        static void ParseGpu(string text)
        {
            // one line per GPU ("util, memUsed, memTotal"); the meters show the
            // first card — the one basalt's default GPU 0 maps to
            foreach (string line in text.Split('\n'))
            {
                string[] parts = line.Split(',');
                if (parts.Length < 3) continue;
                double util, used, total;
                if (double.TryParse(parts[0], out util)
                    && double.TryParse(parts[1], out used)
                    && double.TryParse(parts[2], out total) && total > 0)
                {
                    GpuPercent = util;
                    VramPercent = 100.0 * used / total;
                    return;
                }
            }
        }
    }

    /// <summary>Geist / Geist Mono — the two families the basalt dashboard sets
    /// its type in (serve/web/app.css: --font-sans / --font-mono). The web build
    /// ships them as woff2 variable fonts, which GDI+ cannot read, so the static
    /// TTF instances (tools/fontgen.py, see fonts/OFL.txt) are embedded as
    /// managed resources and unpacked to %TEMP% on first use. Every family falls
    /// back to the system faces this app used before Geist was embedded, so a
    /// failed unpack degrades the look, never the function.</summary>
    internal static class Fonts
    {
        static PrivateFontCollection _pfc;
        static bool _done;

        static FontFamily Installed(string name)
        {
            foreach (FontFamily ff in FontFamily.Families)
                if (ff.Name == name) return ff;
            return null;
        }

        static FontFamily Or(FontFamily a, FontFamily b) { return a != null ? a : b; }

        // Lazy properties, not eager fields: the CLR may run a static class's
        // field initializers (Ui.SectionCap and friends) before Main gets to call
        // EnsureLoaded — a static class with no explicit static constructor is
        // beforefieldinit, so its cctor can be hoisted. Eager fields would bake in
        // the pre-load fallback; routing every read through EnsureLoaded makes the
        // families correct no matter which initializer asks first.
        static FontFamily _sans, _sansMed, _mono, _monoMed;

        public static FontFamily Sans { get { EnsureLoaded(); return _sans; } }
        public static FontFamily SansMed { get { EnsureLoaded(); return _sansMed; } }
        public static FontFamily Mono { get { EnsureLoaded(); return _mono; } }
        public static FontFamily MonoMed { get { EnsureLoaded(); return _monoMed; } }

        /// <summary>Unpack the embedded faces and resolve the families. Idempotent;
        /// the property getters call it, and Main / RenderMode call it up front too.</summary>
        public static void EnsureLoaded()
        {
            if (_done) return;
            _done = true;
            _sans = Or(Installed("Segoe UI"), FontFamily.GenericSansSerif);
            _sansMed = Or(Installed("Segoe UI Semibold"), _sans);
            _mono = Or(Installed("Consolas"), FontFamily.GenericMonospace);
            _monoMed = _mono;
            try
            {
                _pfc = new PrivateFontCollection();
                string dir = Path.Combine(Path.GetTempPath(), "SaltLauncher", "fonts-v2");
                Directory.CreateDirectory(dir);
                // Geist 400 + 700 share the family "Geist" (Bold style resolves
                // inside it); the 500 weight is its own family, "Geist Medium",
                // the Windows convention for a non-roman face (Segoe UI Semibold).
                if (Add(dir, "geist-400.ttf") && Add(dir, "geist-700.ttf"))
                    _sans = Or(Fam("Geist"), _sans);
                if (Add(dir, "geist-500.ttf"))
                    _sansMed = Or(Fam("Geist Medium"), _sansMed);
                if (Add(dir, "geist-mono-400.ttf"))
                    _mono = Or(Fam("Geist Mono"), _mono);
                if (Add(dir, "geist-mono-500.ttf"))
                    _monoMed = Or(Fam("Geist Mono Medium"), _mono);
            }
            catch { }
        }

        static bool Add(string dir, string file)
        {
            try
            {
                string path = Path.Combine(dir, file);
                if (!File.Exists(path) || new FileInfo(path).Length == 0)
                {
                    using (Stream s = typeof(Fonts).Assembly
                        .GetManifestResourceStream("SaltLauncher.fonts." + file))
                    {
                        if (s == null) return false;  // selftest build embeds no fonts
                        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
                            s.CopyTo(fs);
                    }
                }
                _pfc.AddFontFile(path);
                return true;
            }
            catch { return false; }
        }

        static FontFamily Fam(string name)
        {
            if (_pfc == null) return null;
            foreach (FontFamily ff in _pfc.Families)
                if (ff.Name == name) return ff;
            return null;
        }
    }

    // ---------- shared UI helpers ----------

    internal static class Ui
    {
        // Caption scale, one size and two faces — the basalt dashboard's two
        // caption styles. Section headers (PREFILL) are tracked uppercase Geist
        // Mono Medium, its .k; field captions (used tokens, requests) are Geist
        // regular, its .leg labels. The weight and the case carry the hierarchy
        // instead of the point size.
        public static readonly Font SectionCap = new Font(Fonts.MonoMed, 8.5f);
        public static readonly Font FieldCap = new Font(Fonts.Sans, 8.5f);

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        /// <summary>Dark title bar via DWM (Win11 / Win10 20H1+; older builds use attr 19).</summary>
        public static void DarkTitleBar(Form f)
        {
            try
            {
                int on = 1;
                if (DwmSetWindowAttribute(f.Handle, 20, ref on, 4) != 0)
                    DwmSetWindowAttribute(f.Handle, 19, ref on, 4);
                // The system's "show accent colour on title bars" setting can
                // repaint an active window's caption over the immersive-dark
                // attribute at any time; the explicit caption colour (Win11
                // 22000+) pins the bar to the dashboard grey regardless of when
                // DWM composes or repaints it.
                int caption = 0x002B2B2B;   // the main window's caption grey (BGR-symmetric)
                DwmSetWindowAttribute(f.Handle, 35, ref caption, 4);
            }
            catch { }
        }


        public static Label Lbl(string text, Font font, Color fore)
        {
            return Lbl(text, font, fore, Theme.Bg);
        }

        public static Label Lbl(string text, Font font, Color fore, Color back)
        {
            return new Label
            {
                Text = text,
                AutoSize = true,
                Font = font,
                ForeColor = fore,
                BackColor = back,
                TextAlign = ContentAlignment.MiddleLeft,
            };
        }

        /// <summary>Compact token count for the dashboard's context figure:
        /// 871 → "871", 8710 → "8.7k", 153600 → "153.6k". The decimal appears
        /// only when it carries a digit, so 12000 reads "12k". The context
        /// figure pairs two of these ("87.9k / 153.6k") where the full numbers
        /// would not fit beside their captions.</summary>
        public static string K(int n)
        {
            if (n < 1000) return n.ToString(CultureInfo.InvariantCulture);
            double k = n / 1000.0;
            return k.ToString("0.#", CultureInfo.InvariantCulture) + "k";
        }

        public static TextBox Box(int width, string text)
        {
            return new TextBox
            {
                Width = width,
                Text = text,
                BackColor = Theme.Field,
                ForeColor = Theme.Text,
                BorderStyle = BorderStyle.FixedSingle,
            };
        }

        /// <summary>One options-grid cell row: the caption sits in a fixed-width
        /// slot — every caption in the window shares the widest one, measured in
        /// AdvancedForm's constructor — so fields line up down the column instead
        /// of drifting with caption length. Up to three controls follow; returns
        /// the panel, the caller places it in the grid. An empty caption leaves
        /// the slot out (a bare control cell).</summary>
        public static Panel Cell(int capW, string caption, Control a, Control b, Control c)
        {
            var row = new Panel { BackColor = Theme.Bg, Margin = new Padding(3, 2, 0, 2) };
            int x = 0;
            if (caption.Length > 0)
            {
                // The dashboard's field-caption style (used tokens · context ·
                // requests): regular Geist at the caption size, muted ink.
                var l = Lbl(caption, FieldCap, Theme.Muted);
                l.AutoSize = false;
                l.Size = new Size(capW, 26);
                row.Controls.Add(l);
                x = capW + 3;
            }
            if (a != null) { a.Location = new Point(x, 0); x += a.Width + 3; row.Controls.Add(a); }
            if (b != null) { b.Location = new Point(x, 0); x += b.Width + (c != null ? 3 : 0); row.Controls.Add(b); }
            if (c != null) { c.Location = new Point(x, 0); x += c.Width; row.Controls.Add(c); }
            row.Size = new Size(x, 26);
            return row;
        }

        /// <summary>A full-width hairline divider — the basalt dashboard separates
        /// its header, chart and footer blocks with thin rules.</summary>
        public static Panel Rule()
        {
            var p = new Panel { Dock = DockStyle.Fill, Margin = new Padding(3, 0, 3, 0), BackColor = Theme.Bg };
            p.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (var pen = new Pen(Theme.Hairline))
                    e.Graphics.DrawLine(pen, 0, p.Height / 2, p.Width - 1, p.Height / 2);
            };
            // ResizeRedraw is protected; a resize hook does the same job — without it
            // the line is only painted where the old bounds happened to end.
            p.Resize += delegate { p.Invalidate(); };
            return p;
        }

        /// <summary>Rounded-rectangle path, radius d/2 — the pill outline the
        /// dashboard's buttons and the folder dropdown share.</summary>
        public static GraphicsPath Rounded(Rectangle r, int radius)
        {
            int d = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(r.Left, r.Top, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    /// <summary>Flat dark button with a rounded 1px outline — the basalt
    /// dashboard's "Unload" pill. Owner-drawn so the corners can round; hover and
    /// press shade the fill one step, the ink stays the accent (or neutral grey).</summary>
    internal sealed class RoundedButton : Button
    {
        readonly int _radius = 5;
        Color _ink;
        Color _border;

        public RoundedButton(string text, Color ink, Color border)
        {
            _ink = ink;
            _border = border;
            Text = text;
            // basalt sets its pills, toggles and accent buttons in medium-weight
            // sans (.unload / .tog / .auth button), not the body regular
            Font = new Font(Fonts.SansMed, 9f);
            AutoSize = true;
            FlatStyle = FlatStyle.Flat;
            BackColor = Theme.Bg;
            ForeColor = ink;
            Padding = new Padding(11, 2, 11, 2);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public Color Ink
        {
            get { return _ink; }
            set { _ink = value; ForeColor = value; Invalidate(); }
        }

        public Color BorderInk
        {
            get { return _border; }
            set { _border = value; Invalidate(); }
        }

        // AutoSize would otherwise ask ButtonBase, which pads the pill out to
        // 33px — taller than any row in the dashboard, so the buttons overflow
        // and read as cut off. Tight pill instead: text + padding + 1px edge.
        public override Size GetPreferredSize(Size proposedSize)
        {
            Size txt = TextRenderer.MeasureText(Text, Font);
            return new Size(txt.Width + Padding.Horizontal + 2,
                            txt.Height + Padding.Vertical + 2);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            using (var bg = new SolidBrush(Theme.Bg))
                g.FillRectangle(bg, ClientRectangle);

            bool pressed = Enabled && MouseButtons == MouseButtons.Left;
            bool hover = Enabled && !pressed
                && ClientRectangle.Contains(PointToClient(Control.MousePosition));
            Color fill = Theme.Bg;
            if (pressed) fill = Color.FromArgb(50, 50, 50);
            else if (hover) fill = Color.FromArgb(40, 40, 40);

            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            int d = _radius * 2;
            using (var path = new GraphicsPath())
            {
                path.AddArc(r.Left, r.Top, d, d, 180, 90);
                path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
                path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                using (var fb = new SolidBrush(fill))
                    g.FillPath(fb, path);
                Color edge = Enabled ? _border : Color.FromArgb(64, 64, 64);
                using (var pen = new Pen(edge, 1f))
                    g.DrawPath(pen, path);
            }

            Color ink = Enabled ? _ink : Color.FromArgb(110, 110, 110);
            TextRenderer.DrawText(g, Text, Font, r, ink,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
                | TextFormatFlags.NoPrefix);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
    }

    /// <summary>Rounded dark field with a hairline border and a chevron button,
    /// over a custom-drawn popup list (ListPopup) instead of the system list the
    /// native ComboBox drops down — shared by the launcher row's folder field
    /// and the Advanced window's option lists (which re-value the sheet's
    /// Caption/Glyphs/EmptyText cosmetics). The field stays editable, so a path
    /// or value can always be typed whole, and typing filters the list live,
    /// browser-address-bar style. The chevron flips and takes the accent ink
    /// while the list is open.</summary>
    internal sealed class ListCombo : Control
    {
        const int Radius = 5;
        const int ArrowW = 20;   // chevron hit strip at the right edge
        const int FieldH = 26;
        const int WM_LBUTTONDOWN = 0x0201;

        readonly TextBox _txt;
        readonly ListPopup _popup;
        readonly OutsideClickFilter _filter;
        bool _hoverArrow;
        bool _settingText;

        // Control defines a TextChanged too; this control raises its own, and
        // every consumer here sees the ListCombo-typed member.
        public new event EventHandler TextChanged;

        public ListCombo()
        {
            _popup = new ListPopup();
            _popup.Combo = this;
            _filter = new OutsideClickFilter(this);

            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Height = FieldH;

            _txt = new TextBox
            {
                BorderStyle = BorderStyle.None,
                BackColor = Theme.Field,
                ForeColor = Theme.Text,
                Font = new Font(Fonts.Sans, 9.5f),
            };
            // Unlike the native combo this replaces — which selected the whole
            // path on focus under the system's saturated blue highlight — a
            // plain field only highlights what the user actually selects.
            _txt.GotFocus += delegate { Invalidate(); };
            _txt.LostFocus += delegate { Invalidate(); };
            _txt.KeyDown += Txt_KeyDown;
            _txt.TextChanged += delegate
            {
                if (!_settingText)
                {
                    _popup.Filter(Text);
                    if (!_popup.Visible) ShowPopupCore();
                }
                if (TextChanged != null) TextChanged(this, EventArgs.Empty);
            };
            Controls.Add(_txt);
            LayoutText();
        }

        public override string Text
        {
            get { return _txt.Text; }
            set
            {
                _settingText = true;
                _txt.Text = value;
                _settingText = false;
                Invalidate();
            }
        }

        public void SetItems(string[] items) { _popup.SetItems(items); }

        // Sheet cosmetics, forwarded to the popup: the folder field keeps its
        // RECENT caption and folder glyphs; an option list drops both.
        public string Caption { get { return _popup.Caption; } set { _popup.Caption = value; } }
        public bool Glyphs { get { return _popup.Glyphs; } set { _popup.Glyphs = value; } }
        public string EmptyText { get { return _popup.EmptyText; } set { _popup.EmptyText = value; } }

        public void TogglePopup()
        {
            if (_popup.Visible) ClosePopup();
            else OpenList();
        }

        void OpenList()
        {
            if (_popup.Visible) return;
            // Drop down the full history, not a filter on the field's text:
            // the field carries the whole current path, so filtering the
            // sheet by it hid every other recent folder — the list showed at
            // most the folder already typed in. Narrowing is the typing
            // path's job; TextChanged filters live as keys land.
            _popup.Filter("");
            ShowPopupCore();
        }

        void ShowPopupCore()
        {
            _popup.Show();
            Form owner = FindForm();
            if (owner != null)
            {
                owner.Deactivate += OnOwnerInactive;
                owner.Move += OnOwnerInactive;
            }
            Application.AddMessageFilter(_filter);
            Invalidate();
        }

        void OnOwnerInactive(object sender, EventArgs e) { ClosePopup(); }

        void ClosePopup()
        {
            if (_popup.Visible) _popup.Hide();
            Form owner = FindForm();
            if (owner != null)
            {
                owner.Deactivate -= OnOwnerInactive;
                owner.Move -= OnOwnerInactive;
            }
            Application.RemoveMessageFilter(_filter);
            Invalidate();
        }

        /// <summary>Commit a picked folder: set it, park the caret at the end,
        /// close the list. Programmatic sets don't re-filter or re-open.</summary>
        public void SetTextCommit(string text)
        {
            _settingText = true;
            _txt.Text = text;
            _settingText = false;
            _txt.SelectionStart = _txt.TextLength;
            _txt.SelectionLength = 0;
            ClosePopup();
        }

        void Txt_KeyDown(object sender, KeyEventArgs e)
        {
            switch (e.KeyCode)
            {
                case Keys.Down:
                case Keys.Up:
                    OpenList();
                    _popup.MoveSel(e.KeyCode == Keys.Down ? 1 : -1);
                    e.Handled = true;
                    break;
                case Keys.F4:
                    TogglePopup();
                    e.Handled = true;
                    break;
                case Keys.Escape:
                    if (_popup.Visible) { ClosePopup(); e.Handled = true; }
                    break;
                case Keys.Enter:
                    if (_popup.Visible)
                    {
                        if (!_popup.TryCommit()) ClosePopup();
                        e.Handled = true;
                    }
                    break;
                case Keys.Tab:
                    ClosePopup();
                    break;
            }
        }

        void LayoutText()
        {
            // OnSizeChanged can fire from the ctor's Height set, before _txt exists
            if (_txt == null) return;
            int h = _txt.PreferredHeight;
            // The field keeps room for the longest value each list carries
            // ("dynamic" in Geist 9.5f is 59px): chevron strip plus a small
            // inset, no more — a narrow option field was clipping its own text.
            _txt.SetBounds(7, Math.Max(0, (Height - h) / 2), Width - ArrowW - 10, h);
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            LayoutText();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            bool over = e.X >= Width - ArrowW;
            if (over != _hoverArrow) { _hoverArrow = over; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (_hoverArrow) { _hoverArrow = false; Invalidate(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && e.X >= Width - ArrowW)
            {
                TogglePopup();
                return;
            }
            _txt.Focus();
            base.OnMouseDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            using (var path = Ui.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Radius))
            {
                using (var fb = new SolidBrush(Theme.Field))
                    g.FillPath(fb, path);
                Color edge = _txt.Focused || _popup.Visible ? Theme.FieldFocus : Theme.BtnBorder;
                using (var pen = new Pen(edge, 1f))
                    g.DrawPath(pen, path);
            }

            // chevron — flips up and takes the accent ink while the list is open
            int cx = Width - ArrowW / 2;
            int cy = Height / 2;
            Color ink = _popup.Visible ? Theme.Orange : (_hoverArrow ? Theme.Text : Theme.Muted);
            using (var pen = new Pen(ink, 1.6f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                if (_popup.Visible)
                {
                    g.DrawLine(pen, cx - 4, cy + 2, cx, cy - 2);
                    g.DrawLine(pen, cx, cy - 2, cx + 4, cy + 2);
                }
                else
                {
                    g.DrawLine(pen, cx - 4, cy - 2, cx, cy + 2);
                    g.DrawLine(pen, cx, cy + 2, cx + 4, cy - 2);
                }
            }
        }

        /// <summary>Closes the list when a click lands anywhere outside it.</summary>
        sealed class OutsideClickFilter : IMessageFilter
        {
            readonly ListCombo _c;
            public OutsideClickFilter(ListCombo c) { _c = c; }
            public bool PreFilterMessage(ref Message m)
            {
                if (m.Msg == WM_LBUTTONDOWN && m.HWnd != _c._popup.Handle)
                    _c.ClosePopup();
                return false;
            }
        }
    }

    /// <summary>The dropdown's list sheet: a borderless top-level window
    /// drawn in the dashboard's dark — rounded hairline border, hover and
    /// keyboard shading with an orange accent bar — filtered live against what
    /// the field shows. The caption, folder glyphs and empty-list line are
    /// per-use cosmetics: the folder field keeps all three, an option list
    /// drops the caption band and glyphs. It never activates on click
    /// (WS_EX_NOACTIVATE), so the caret stays in the field.</summary>
    internal sealed class ListPopup : Form
    {
        const int Radius = 5;
        const int RowH = 26;
        const int CapH = 24;

        readonly Font _cap = new Font(Fonts.Sans, 7.5f);
        readonly Font _row = new Font(Fonts.Sans, 9.5f);

        // Sheet cosmetics — the folder field's defaults. A null Caption drops
        // the band entirely and starts the rows at the top edge.
        public string Caption = "RECENT";
        public bool Glyphs = true;
        public string EmptyText = "no matching folders";

        ListCombo _combo;
        readonly List<string> _items = new List<string>();
        readonly List<string> _shown = new List<string>();
        int _sel = -1;

        public ListCombo Combo
        {
            get { return _combo; }
            set { _combo = value; }
        }

        /// <summary>Height the caption band takes; a null caption → no band.</summary>
        int CaptionH { get { return Caption == null ? 0 : CapH; } }

        public ListPopup()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            // SizeAndPlace positions the sheet relative to the field; without
            // Manual the default start position overrides Left/Top on Show.
            StartPosition = FormStartPosition.Manual;
            BackColor = Theme.Field;
            ForeColor = Theme.Text;
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw, true);
        }

        // Never activate on click (the managed ShowWithoutActivating is not in
        // the framework reference this builds against): WS_EX_NOACTIVATE keeps
        // the caret in the field above while rows are hovered and picked.
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x08000000;   // WS_EX_NOACTIVATE
                return cp;
            }
        }

        public void SetItems(string[] items)
        {
            _items.Clear();
            _items.AddRange(items);
            if (Visible) Filter(_combo.Text);
        }

        /// <summary>Recompute the filtered view, size and place; the caller
        /// decides whether the sheet is visible.</summary>
        public void Filter(string query)
        {
            query = (query ?? "").Trim();
            _shown.Clear();
            foreach (string s in _items)
                if (query.Length == 0 || s.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    _shown.Add(s);
            _sel = -1;
            SizeAndPlace();
            Invalidate();
        }

        public void MoveSel(int dir)
        {
            if (_shown.Count == 0) return;
            if (_sel < 0) _sel = dir > 0 ? 0 : _shown.Count - 1;
            else
            {
                _sel += dir;
                if (_sel < 0) _sel = 0;
                else if (_sel >= _shown.Count) _sel = _shown.Count - 1;
            }
            Invalidate();
        }

        /// <summary>Commit the keyboard/hover selection; false when nothing is
        /// selected, in which case Enter just closes.</summary>
        public bool TryCommit()
        {
            if (_sel < 0 || _sel >= _shown.Count) return false;
            _combo.SetTextCommit(_shown[_sel]);
            return true;
        }

        int RowAt(int y)
        {
            if (_shown.Count == 0 || y < CaptionH) return -1;
            int i = (y - CaptionH) / RowH;
            return i < _shown.Count ? i : -1;
        }

        void SizeAndPlace()
        {
            int rows = _shown.Count == 0 ? 1 : _shown.Count;
            Width = Math.Min(Math.Max(_combo.Width, 240), 460);
            Height = CaptionH + rows * RowH + 6;
            Point p = _combo.PointToScreen(new Point(0, _combo.Height + 3));
            Rectangle va = SystemInformation.VirtualScreen;
            if (p.Y + Height > va.Bottom)   // near the screen bottom: flip above
                p.Y = _combo.PointToScreen(new Point(0, 0)).Y - Height - 3;
            Left = p.X;
            Top = p.Y;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            ApplyRegion();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            ApplyRegion();
        }

        void ApplyRegion()
        {
            if (Width < Radius * 2 || Height < Radius * 2) return;
            using (var path = Ui.Rounded(new Rectangle(0, 0, Width, Height), Radius))
                Region = new Region(path);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int i = RowAt(e.Y);
            if (i != _sel) { _sel = i; Invalidate(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                int i = RowAt(e.Y);
                if (i >= 0) _combo.SetTextCommit(_shown[i]);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            using (var fb = new SolidBrush(Theme.Field))
                g.FillRectangle(fb, ClientRectangle);

            if (Caption != null)
                TextRenderer.DrawText(g, Caption, _cap, new Rectangle(10, 4, Width - 20, CapH - 8),
                    Theme.Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                    | TextFormatFlags.NoPrefix);

            if (_shown.Count == 0)
            {
                TextRenderer.DrawText(g, EmptyText, _row,
                    new Rectangle(10, CaptionH, Width - 20, RowH), Theme.Muted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                    | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            }
            else
            {
                for (int i = 0; i < _shown.Count; i++)
                {
                    Rectangle rr = new Rectangle(4, CaptionH + i * RowH, Width - 8, RowH);
                    bool hot = i == _sel;
                    if (hot)
                    {
                        using (var hb = new SolidBrush(Color.FromArgb(46, 46, 46)))
                            g.FillRectangle(hb, rr);
                        using (var ab = new SolidBrush(Theme.Orange))
                            g.FillRectangle(ab, new Rectangle(rr.Left, rr.Top + 4, 2, rr.Height - 8));
                    }
                    int tx = rr.Left + 10;
                    if (Glyphs)
                    {
                        DrawFolder(g, new Rectangle(rr.Left + 7, rr.Top + (RowH - 10) / 2, 14, 10),
                            hot ? Theme.Text : Theme.Muted);
                        tx = rr.Left + 30;
                    }
                    TextRenderer.DrawText(g, _shown[i], _row,
                        new Rectangle(tx, rr.Top, rr.Right - tx - 6, rr.Height),
                        Theme.Text,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                        | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine
                        | TextFormatFlags.EndEllipsis);
                }
            }

            using (var path = Ui.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Radius))
                using (var pen = new Pen(Theme.BtnBorder, 1f))
                    g.DrawPath(pen, path);
        }

        /// <summary>Small outlined folder with a tab step — drawn, not a font
        /// glyph: icon faces vary across builds and a missing face degrades to
        /// tofu boxes.</summary>
        static void DrawFolder(Graphics g, Rectangle r, Color ink)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var pts = new PointF[]
            {
                new PointF(r.Left, r.Top + 2.5f),
                new PointF(r.Left + 4.5f, r.Top + 2.5f),
                new PointF(r.Left + 6f, r.Top + 4.5f),
                new PointF(r.Right, r.Top + 4.5f),
                new PointF(r.Right, r.Bottom),
                new PointF(r.Left, r.Bottom),
            };
            using (var pen = new Pen(ink, 1.2f))
            using (var path = new GraphicsPath())
            {
                pen.LineJoin = LineJoin.Round;
                path.AddPolygon(pts);
                g.DrawPath(pen, path);
            }
        }
    }

    /// <summary>Small-caps section header with letter-tracking (PREFILL) — the
    /// basalt dashboard sets its captions in tracked uppercase Geist Mono; plain
    /// Geist at the same size reads cramped by comparison.</summary>
    internal sealed class TrackedLabel : Label
    {
        public float Tracking = 1.0f;
        float[] _adv;   // true per-glyph advances, cached (see ComputeAdv)

        public TrackedLabel(string text, Font font, Color fore)
        {
            Text = text;
            Font = font;
            ForeColor = fore;
            BackColor = Theme.Bg;
            AutoSize = true;
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw, true);
        }

        // True per-glyph advance widths. TextRenderer.MeasureText adds a constant
        // overhead to every call (a lone "D" at 8.5pt measures 15px where its real
        // advance is ~8), so measuring glyph-by-glyph spreads the letters apart
        // and overflows the label. The overhead cancels between two measures: the
        // advance of glyph i is ME(text[0..i+1]) - ME(text[0..i]). The first glyph
        // has no preceding prefix, so cancel it with the pair ME("XY") - ME("Y").
        void ComputeAdv()
        {
            int n = Text.Length;
            _adv = new float[n];
            using (var g = Graphics.FromHwnd(IntPtr.Zero))
            {
                Size[] pre = new Size[n + 1];
                for (int i = 1; i <= n; i++)
                    pre[i] = TextRenderer.MeasureText(g, Text.Substring(0, i), Font);
                for (int i = 0; i < n; i++)
                {
                    if (i == 0 && n > 1)
                        _adv[0] = pre[2].Width
                            - TextRenderer.MeasureText(g, Text.Substring(1, 1), Font).Width;
                    else
                        _adv[i] = pre[i + 1].Width - pre[i].Width;
                }
            }
        }

        void EnsureAdv()
        {
            if (_adv == null || _adv.Length != Text.Length) ComputeAdv();
        }

        /// <summary>Horizontal extent of the tracked text, exactly as OnPaint draws it.</summary>
        public float DrawnWidth
        {
            get
            {
                EnsureAdv();
                float w = 0;
                foreach (float a in _adv) w += a;
                return w + Tracking * (Text.Length - 1);
            }
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            using (var g = Graphics.FromHwnd(IntPtr.Zero))
                return new Size((int)Math.Ceiling(DrawnWidth) + 1,
                    TextRenderer.MeasureText(g, Text, Font).Height);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            EnsureAdv();
            Size full = TextRenderer.MeasureText(g, Text, Font);
            float y = (Height - full.Height) / 2f;
            float x = 0;
            for (int i = 0; i < Text.Length; i++)
            {
                TextRenderer.DrawText(g, Text[i].ToString(), Font,
                    new Point((int)Math.Round(x), (int)Math.Round(y)), ForeColor);
                x += _adv[i] + Tracking;
            }
        }
    }

    /// <summary>The eight-spoke asterisk beside the title — drawn, not a glyph,
    /// so it renders identically on every font-fallback chain.</summary>
    internal sealed class StarIcon : Control
    {
        public StarIcon()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Size = new Size(15, 15);
            BackColor = Theme.Bg;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(BackColor);
            float cx = Width / 2f, cy = Height / 2f, rad = 6.1f;
            using (var pen = new Pen(Theme.Orange, 2.1f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                for (int i = 0; i < 4; i++)
                {
                    double a = i * Math.PI / 4.0;
                    float dx = (float)(Math.Cos(a) * rad);
                    float dy = (float)(Math.Sin(a) * rad);
                    g.DrawLine(pen, cx - dx, cy - dy, cx + dx, cy + dy);
                }
            }
        }
    }

    /// <summary>Single-series throughput sparkline: 2px round-cap line in the series
    /// hue over an area wash, hairline baseline, one clean rounded max label.
    /// No legend — the "DECODE" caption above names the series.</summary>
    internal sealed class Sparkline : Control
    {
        readonly List<double> _samples = new List<double>();
        readonly int _max = 100;
        double _ceiling = 1;
        double _dataMax;

        public Sparkline()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Bg;
            Height = 64;
            // the axis ceiling label mirrors basalt's .ch .tk — mono, secondary ink
            Font = new Font(Fonts.Mono, 7.5f);
        }

        public void AddSample(double v)
        {
            // GDI+ rejects non-finite coordinates (OverflowException in DrawLines);
            // the log parser can in principle yield NaN/Infinity tokens, so drop them.
            if (double.IsNaN(v) || double.IsInfinity(v)) return;
            _samples.Add(v);
            while (_samples.Count > _max) _samples.RemoveAt(0);
            RecomputeCeiling();
            Invalidate();
        }

        public void Reset()
        {
            _samples.Clear();
            _ceiling = 1;
            _dataMax = 0;
            Invalidate();
        }

        void RecomputeCeiling()
        {
            double max = 0;
            for (int i = 0; i < _samples.Count; i++) if (_samples[i] > max) max = _samples[i];
            _dataMax = max;
            _ceiling = NiceCeil(max);
        }

        // round the axis top to a clean 1/2/5 × 10^n number
        static double NiceCeil(double v)
        {
            if (v <= 0) return 1;
            double exp = Math.Floor(Math.Log10(v));
            double pow = Math.Pow(10.0, exp);
            double frac = v / pow;
            double nice = frac <= 1 ? 1 : frac <= 2 ? 2 : frac <= 5 ? 5 : 10;
            return nice * pow;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int w = Width, h = Height;

            using (var bg = new SolidBrush(BackColor))
                g.FillRectangle(bg, 0, 0, w, h);

            // hairline baseline, one step off the surface, solid (never dashed)
            using (var pen = new Pen(Theme.Baseline))
                g.DrawLine(pen, 0, h - 1, w - 1, h - 1);

            // Nothing in the window: every sample is zero, so every point would
            // land on the baseline and the 2px series would read as a solid orange
            // rule across the panel — a divider, not a chart. The bare baseline is
            // the honest empty state, and it agrees with the hero showing "—".
            if (_dataMax <= 0) return;

            // the one direct label (axis ceiling); secondary ink, never the series hue
            string cap = _ceiling.ToString("0.#", CultureInfo.InvariantCulture);
            Size capSize = TextRenderer.MeasureText(g, cap, Font);
            using (var tb = new SolidBrush(Theme.Muted))
                g.DrawString(cap, Font, tb, w - 3 - capSize.Width, 2);

            // DrawLines needs at least 2 points — a 1-point array makes GDI+ throw
            // "Parameter is not valid". One sample in: nothing to draw yet.
            int n = _samples.Count;
            if (n < 2) return;

            double ceil = _ceiling > 0 ? _ceiling : 1;
            var pts = new PointF[n];
            for (int i = 0; i < n; i++)
            {
                float x = n == 1 ? w - 3 : 1f + (float)i / (n - 1) * (w - 5f);
                double frac = _samples[i] / ceil;
                if (frac > 1) frac = 1;
                pts[i] = new PointF(x, h - 3f - (float)frac * (h - 22f));
            }

            // area wash: the series hue at ~25% opacity — the basalt dashboard's
            // chart reads with a clearly visible fill under the line, never a
            // saturated block
            using (var path = new GraphicsPath())
            {
                path.AddLines(pts);
                path.AddLine(pts[n - 1], new PointF(pts[0].X, h - 1));
                path.CloseFigure();
                using (var wash = new SolidBrush(Color.FromArgb(60, Theme.Orange)))
                    g.FillPath(wash, path);
            }

            // 2px line, round join and caps
            using (var pen = new Pen(Theme.Orange, 2f))
            {
                pen.LineJoin = LineJoin.Round;
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawLines(pen, pts);
            }
        }
    }

    /// <summary>The thin fill bar under the context figure: a recessive track
    /// with the series orange filling toward the right as the window fills,
    /// stepping to amber at 75% and red at 90% — the same status steps the
    /// status word wears. It lives in a short strip of its own beneath the
    /// figures row and spans the context field's columns, so the fill reads as
    /// "this request against this window", not as a rule under the whole row.
    /// With no figure yet (or nothing to fill) only the track shows, the honest
    /// empty state, like the sparkline's bare baseline.</summary>
    internal sealed class CtxBar : Control
    {
        public int Used;       // prompt tokens of the latest request
        public int Max;        // the configured context window
        public bool HasValue;

        public CtxBar()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Bg;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            int w = Width, h = Height;
            if (w <= 0 || h <= 0) return;

            using (var bg = new SolidBrush(BackColor))
                g.FillRectangle(bg, 0, 0, w, h);
            if (w < 4) return;

            // track: one step up from the surface, the same ink the inputs wear;
            // the 3px bar sits at the top of its strip, just under the figures
            const int barH = 3;
            using (var tb = new SolidBrush(Theme.Field))
                g.FillRectangle(tb, 0, 0, w, barH);

            if (!HasValue || Max <= 0 || Used <= 0) return;
            double frac = (double)Used / Max;
            if (frac <= 0) return;
            if (frac > 1) frac = 1;
            Color ink = frac >= 0.9 ? Theme.Red : frac >= 0.75 ? Theme.Amber : Theme.Orange;
            int fw = (int)Math.Round(frac * w);
            if (fw < 1) fw = 1;   // a sliver still reads as "some of the window is used"
            using (var b = new SolidBrush(ink))
                g.FillRectangle(b, 0, 0, fw, barH);
        }
    }

    /// <summary>One usage meter for the top strip: a capsule pill whose left end
    /// carries the caption and the percentage in ink, the rest a track filled
    /// proportionally with the meter's accent. A null value (no data — e.g. GPU
    /// on a machine without nvidia-smi) reads "—" over an empty track.</summary>
    internal sealed class PillMeter : Control
    {
        readonly string _caption;
        readonly Color _ink;
        readonly Font _capFont, _valFont;
        readonly Timer _anim = new Timer();
        double? _target;
        double _shown;
        string _label = "—";

        public PillMeter(string caption, Color ink)
        {
            _caption = caption;
            _ink = ink;
            _capFont = new Font(Fonts.Sans, 8f);
            _valFont = new Font(Fonts.MonoMed, 9f);
            _anim.Interval = 50;
            _anim.Tick += AnimStep;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Bg;
        }

        public void SetValue(double? pct)
        {
            _target = pct;
            if (!pct.HasValue)
            {
                _shown = 0;
                _anim.Enabled = false;
                if (_label != "—") { _label = "—"; Invalidate(); }
                return;
            }
            // ease the fill toward the new reading instead of jumping: the strip
            // should breathe, not snap. Idle ticks leave the timer off.
            if (Math.Abs(_shown - pct.Value) >= 0.5)
            {
                _anim.Enabled = true;
            }
            else
            {
                // settled (or within rounding of) the target — print the figure
                // directly rather than spinning the timer up for a sub-half step
                _shown = pct.Value;
                string label = ((int)Math.Round(_shown)) + "%";
                if (label != _label) { _label = label; Invalidate(); }
            }
        }

        void AnimStep(object sender, EventArgs e)
        {
            double? t = _target;
            if (!t.HasValue) { _anim.Enabled = false; return; }
            double diff = t.Value - _shown;
            if (Math.Abs(diff) < 0.5)
            {
                _shown = t.Value;
                _anim.Enabled = false;   // idle until the next reading moves it
            }
            else
            {
                _shown += diff * 0.3;   // ~90% of the gap closed in four ticks
            }
            _label = ((int)Math.Round(_shown)) + "%";
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int w = Width, h = Height;
            if (w <= 4 || h <= 4) return;

            // capsule track: one step up from the surface, the ink the inputs wear
            using (var track = Ui.Rounded(new Rectangle(0, 0, w - 1, h - 1), h / 2))
            using (var tb = new SolidBrush(Theme.Field))
                g.FillPath(tb, track);

            // fixed label zone — caption left, percentage right-aligned before the
            // track — so the fill start never jumps as the digits change width
            const int capX = 9, capW = 32, valW = 34;
            int trackX = capX + capW + valW + 6;
            if (w - 5 - trackX < 6) return;   // too narrow for a meaningful track

            double? v = _target;
            if (v.HasValue)
            {
                // fill eases with _shown; the figure it prints eases with it too
                double frac = _shown / 100.0;
                if (frac < 0) frac = 0;
                if (frac > 1) frac = 1;
                int fw = (int)Math.Round(frac * (w - 5 - trackX));
                if (fw > 0)
                {
                    // Ui.Rounded does not clamp the radius: a sliver of fill would
                    // fold its arcs into each other, so shrink it with the width
                    int rad = Math.Min(h / 2, fw / 2);
                    if (rad < 1) rad = 1;
                    using (var fill = Ui.Rounded(new Rectangle(trackX, 0, fw, h - 1), rad))
                    using (var fb = new SolidBrush(_ink))
                        g.FillPath(fb, fill);
                }
            }

            TextRenderer.DrawText(g, _caption, _capFont,
                new Rectangle(capX, 0, capW, h), Theme.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, _label, _valFont,
                new Rectangle(capX + capW, 0, valW, h), v.HasValue ? Theme.Text : Theme.Muted,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
    }

    /// <summary>"Advanced" window: every basalt serve option, the claude launch
    /// options, and the command preview. Basalt controls are locked (with a note)
    /// while basalt is running; the claude ones stay editable — claude launches
    /// independently of the server.</summary>
    internal sealed class AdvancedForm : Form
    {
        public TextBox TxtDir, TxtMaxCtx, TxtHost, TxtPort, TxtGpu, TxtExtra, TxtPreview;
        public TextBox TxtReasonBudget, TxtThinkLoop, TxtTemp, TxtTopP, TxtTopK;
        public TextBox TxtApiKey, TxtAuthToken, TxtCldExtra;   // claude launch options
        public TextBox TxtAcWindow, TxtMaxOut;                 // auto-compact window · max output tokens
        public ListCombo CmbModel, CmbKv, CmbPle, CmbVision, CmbGpuMode, CmbReason;
        public CheckBox ChkRequestLines;

        Label lblNote;
        RoundedButton btnBrowseDir, btnBrowseModel;
        TableLayoutPanel _grid;
        int _gr;   // next grid row

        public event EventHandler Changed;

        public string CmdText
        {
            get { return TxtPreview.Text; }
            set { TxtPreview.Text = value; }
        }

        public AdvancedForm()
        {
            Text = "Options";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(540, 586);
            // The dashboard's dress throughout: same surface, inks, Geist faces,
            // rounded pills and dropdowns the main window carries.
            Font = new Font(Fonts.Sans, 9f);
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Load += delegate { Ui.DarkTitleBar(this); };
            Activated += delegate { Ui.DarkTitleBar(this); };
            try { Icon = MainForm.LoadAppIcon(); } catch { }

            TxtDir = Ui.Box(280, @"d:\ai\basalt");
            TxtMaxCtx = Ui.Box(70, "153600");
            TxtHost = Ui.Box(90, "127.0.0.1");
            TxtPort = Ui.Box(60, "8080");
            TxtGpu = Ui.Box(50, "");
            TxtExtra = Ui.Box(400, "");
            TxtApiKey = Ui.Box(240, "");
            TxtAuthToken = Ui.Box(100, "basalt");
            TxtCldExtra = Ui.Box(400, "");
            // Blank by default: an empty field drops the env var, so claude keeps
            // its own tuned defaults unless the user asks for a specific figure.
            TxtAcWindow = Ui.Box(70, "");
            TxtMaxOut = Ui.Box(70, "");
            // The advised serve defaults (reasoning + sampling): the fields carry
            // the recommended figures so a fresh install launches the advised
            // command line; blanking a field drops its flag entirely.
            TxtReasonBudget = Ui.Box(60, "32768");
            TxtThinkLoop = Ui.Box(50, "1024");
            TxtTemp = Ui.Box(44, "1.0");
            TxtTopP = Ui.Box(44, "0.95");
            TxtTopK = Ui.Box(44, "20");

            CmbModel = OptList(new string[0], @"models\Qwen4-35B-A3B-NVFP4.basalt", 320);
            CmbKv = OptList(new[] { "fp16", "int8", "nvfp4", "q4_0", "k8v4", "k8v5", "fp8" }, "fp16", 80);
            CmbPle = OptList(new[] { "direct", "ram" }, "ram", 76);
            CmbVision = OptList(new[] { "dynamic", "off", "cpu", "0", "1" }, "dynamic", 94);
            CmbGpuMode = OptList(new[] { "", "peer", "split", "tensor" }, "", 80);
            CmbReason = OptList(new[] { "high", "medium", "low", "none" }, "high", 76);
            ChkRequestLines = new CheckBox
            {
                Text = "--request-lines",
                AutoSize = true,
                Checked = false,
                FlatStyle = FlatStyle.Flat,
                BackColor = Theme.Bg,
                ForeColor = Theme.Text,
            };

            btnBrowseDir = new RoundedButton("…", Theme.Muted, Theme.BtnBorder);
            btnBrowseModel = new RoundedButton("…", Theme.Muted, Theme.BtnBorder);

            // ---- the options grid: two aligned columns ----
            // The old flow wrap let each row land wherever it fitted, so captions
            // drifted and lines broke at arbitrary points. Now the grid is a
            // TableLayoutPanel: every caption shares one fixed-width slot (the
            // widest caption wins, measured here), fields line up down each
            // column, and the BASALT / CLAUDE tracked captions break the form
            // into its two halves the way the dashboard separates its blocks.
            int capW = 0;
            foreach (string s in new string[] { "Basalt dir:", "Model:", "Ctx:", "KV:",
                "PLE-IO:", "Vision:", "Reasoning:", "Reason budget:", "Think loop:",
                "Sampling:", "GPU:", "GPU mode:", "Host:", "Port:", "Extra args:",
                "Autocompact win:", "Max out tokens:" })
                capW = Math.Max(capW, TextRenderer.MeasureText(s, Ui.FieldCap).Width);

            _grid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 15,
                BackColor = Theme.Bg,
                Padding = new Padding(0),
                Margin = new Padding(0),
            };
            _grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            _grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));

            GridRow(SecCaption("BASALT"), true, 24);
            // the two path rows are wide — they span both columns
            GridRow(Ui.Cell(capW, "Basalt dir:", TxtDir, btnBrowseDir, null), true, 30);
            GridRow(Ui.Cell(capW, "Model:", CmbModel, btnBrowseModel, null), true, 30);
            // context + quantisation
            GridPair(Ui.Cell(capW, "Ctx:", TxtMaxCtx, null, null),
                     Ui.Cell(capW, "KV:", CmbKv, null, null));
            GridPair(Ui.Cell(capW, "PLE-IO:", CmbPle, null, null),
                     Ui.Cell(capW, "Vision:", CmbVision, null, null));
            // reasoning + sampling — the advised serve figures; blanking a field
            // (or picking an empty reasoning value) drops its flag from the command
            GridPair(Ui.Cell(capW, "Reasoning:", CmbReason, null, null),
                     Ui.Cell(capW, "Reason budget:", TxtReasonBudget, null, null));
            GridPair(Ui.Cell(capW, "Think loop:", TxtThinkLoop, null, null),
                     Ui.Cell(capW, "GPU:", TxtGpu, null, null));
            // hardware + endpoint
            GridPair(Ui.Cell(capW, "GPU mode:", CmbGpuMode, null, null),
                     Ui.Cell(capW, "Host:", TxtHost, null, null));
            GridPair(Ui.Cell(capW, "Port:", TxtPort, null, null),
                     Ui.Cell(0, "", ChkRequestLines, null, null));
            // sampling rides as one full-width row: three boxes in a row read
            // better than three half-cells, and the boxes carry tooltips naming
            // the flag each feeds
            GridRow(Ui.Cell(capW, "Sampling:", TxtTemp, TxtTopP, TxtTopK), true, 30);
            GridRow(Ui.Cell(capW, "Extra args:", TxtExtra, null, null), true, 30);

            // claude launch options — a tracked caption breaks them from the
            // basalt flags above; they stay editable while basalt runs, since
            // claude launches independently of the server.
            GridRow(SecCaption("CLAUDE"), true, 24);
            // API key + auth token share one row: two auto-width caption/field
            // pairs (the fixed slot is for the single-field columns; a double
            // row can't afford two slots inside 516px).
            var rowKeys = new Panel { BackColor = Theme.Bg, Margin = new Padding(3, 2, 0, 2), Height = 26 };
            var lKey = Ui.Lbl("API key:", Ui.FieldCap, Theme.Muted);
            var lTok = Ui.Lbl("Auth token:", Ui.FieldCap, Theme.Muted);
            lKey.Location = new Point(0, Math.Max(0, (26 - lKey.PreferredHeight) / 2));
            int kx = lKey.PreferredWidth + 4;
            TxtApiKey.Location = new Point(kx, 0);
            int tx = kx + TxtApiKey.Width + 20;
            lTok.Location = new Point(tx, Math.Max(0, (26 - lTok.PreferredHeight) / 2));
            int ax = tx + lTok.PreferredWidth + 4;
            TxtAuthToken.Location = new Point(ax, 0);
            rowKeys.Controls.Add(lKey);
            rowKeys.Controls.Add(TxtApiKey);
            rowKeys.Controls.Add(lTok);
            rowKeys.Controls.Add(TxtAuthToken);
            rowKeys.Size = new Size(ax + TxtAuthToken.Width, 26);
            GridRow(rowKeys, true, 30);
            // The two claude window knobs: blank drops the env var entirely, so
            // claude keeps its own defaults. Tooltips below name each variable.
            GridPair(Ui.Cell(capW, "Autocompact win:", TxtAcWindow, null, null),
                     Ui.Cell(capW, "Max out tokens:", TxtMaxOut, null, null));
            GridRow(Ui.Cell(capW, "Claude args:", TxtCldExtra, null, null), true, 30);

            // name the three sampling boxes after the flags they feed
            var tips = new ToolTip();
            tips.BackColor = Theme.Field;
            tips.ForeColor = Theme.Text;
            tips.SetToolTip(TxtTemp, "--temperature");
            tips.SetToolTip(TxtTopP, "--top-p");
            tips.SetToolTip(TxtTopK, "--top-k");
            tips.SetToolTip(TxtAcWindow, "CLAUDE_CODE_AUTO_COMPACT_WINDOW");
            tips.SetToolTip(TxtMaxOut, "CLAUDE_CODE_MAX_OUTPUT_TOKENS");

            lblNote = new Label
            {
                Dock = DockStyle.Fill,
                AutoEllipsis = true,
                ForeColor = Theme.Amber,
                BackColor = Theme.Bg,
                Text = "basalt is running — stop it to change basalt options",
                TextAlign = ContentAlignment.MiddleLeft,
                Visible = false,
            };

            TxtPreview = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                Font = new Font(Fonts.Mono, 8.5f),
                ScrollBars = ScrollBars.Horizontal,
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Theme.Field,
                ForeColor = Theme.Text,
                WordWrap = false,
            };

            var btnClose = new RoundedButton("Close", Theme.Text, Theme.BtnBorder);
            btnClose.AutoSize = false;
            btnClose.Width = 84;
            btnClose.Dock = DockStyle.Right;
            var btnRow = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
            btnRow.Controls.Add(btnClose);

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 4,
                BackColor = Theme.Bg,
                Padding = new Padding(12, 10, 12, 8),
            };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 438));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            root.Controls.Add(_grid, 0, 0);
            root.Controls.Add(lblNote, 0, 1);
            root.Controls.Add(TxtPreview, 0, 2);
            root.Controls.Add(btnRow, 0, 3);
            Controls.Add(root);

            btnBrowseDir.Click += delegate
            {
                using (var d = new FolderBrowserDialog())
                {
                    if (d.ShowDialog(this) == DialogResult.OK) TxtDir.Text = d.SelectedPath;
                }
            };
            btnBrowseModel.Click += delegate
            {
                using (var d = new OpenFileDialog())
                {
                    d.Filter = "Basalt model (*.basalt)|*.basalt|All files (*.*)|*.*";
                    string dir = TxtDir.Text.Trim();
                    if (Directory.Exists(dir)) d.InitialDirectory = dir;
                    if (d.ShowDialog(this) == DialogResult.OK) CmbModel.Text = d.FileName;
                }
            };
            btnClose.Click += delegate { Close(); };

            EventHandler changed = delegate { if (Changed != null) Changed(this, EventArgs.Empty); };
            TxtDir.TextChanged += changed;
            TxtMaxCtx.TextChanged += changed;
            TxtHost.TextChanged += changed;
            TxtPort.TextChanged += changed;
            TxtGpu.TextChanged += changed;
            TxtExtra.TextChanged += changed;
            TxtReasonBudget.TextChanged += changed;
            TxtThinkLoop.TextChanged += changed;
            TxtTemp.TextChanged += changed;
            TxtTopP.TextChanged += changed;
            TxtTopK.TextChanged += changed;
            TxtApiKey.TextChanged += changed;
            TxtAuthToken.TextChanged += changed;
            TxtCldExtra.TextChanged += changed;
            TxtAcWindow.TextChanged += changed;
            TxtMaxOut.TextChanged += changed;
            // ListCombo raises one TextChanged for typing and for picking a row
            // off the sheet alike — a selection lands through SetTextCommit.
            CmbModel.TextChanged += changed;
            CmbKv.TextChanged += changed;
            CmbPle.TextChanged += changed;
            CmbVision.TextChanged += changed;
            CmbGpuMode.TextChanged += changed;
            CmbReason.TextChanged += changed;
            ChkRequestLines.CheckedChanged += changed;
        }

        /// <summary>Add one row to the options grid: the control goes in column 0
        /// at the current row (spanning both columns when asked), the row style is
        /// appended, and the row counter advances.</summary>
        void GridRow(Control c, bool span, float h)
        {
            _grid.Controls.Add(c, 0, _gr);
            if (span) _grid.SetColumnSpan(c, 2);
            _grid.RowStyles.Add(new RowStyle(SizeType.Absolute, h));
            _gr++;
        }

        /// <summary>Add one two-cell row: a panel in each column, one 30px row.</summary>
        void GridPair(Panel a, Panel b)
        {
            _grid.Controls.Add(a, 0, _gr);
            _grid.Controls.Add(b, 1, _gr);
            _grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            _gr++;
        }

        /// <summary>A tracked section caption (BASALT / CLAUDE) — the dashboard's
        /// PREFILL dress — spanning the grid as a block break.</summary>
        TrackedLabel SecCaption(string text)
        {
            var l = new TrackedLabel(text, Ui.SectionCap, Theme.Muted);
            l.AutoSize = false;
            l.Size = new Size(500, 16);
            l.Margin = new Padding(3, 6, 0, 2);
            return l;
        }

        /// <summary>An option list in the dashboard's dropdown dress: the same
        /// rounded field, chevron and sheet the folder combo carries, minus the
        /// folder caption and glyphs.</summary>
        static ListCombo OptList(string[] items, string selected, int width)
        {
            var c = new ListCombo
            {
                Caption = null,
                Glyphs = false,
                EmptyText = "no matches",
                Width = width,
            };
            c.SetItems(items);
            c.Text = selected;
            return c;
        }

        public void SetRunning(bool running)
        {
            // basalt options only — the claude fields stay editable, claude
            // launches independently of the server.
            lblNote.Visible = running;
            TxtDir.Enabled = !running;
            TxtMaxCtx.Enabled = !running;
            TxtHost.Enabled = !running;
            TxtPort.Enabled = !running;
            TxtGpu.Enabled = !running;
            TxtExtra.Enabled = !running;
            TxtReasonBudget.Enabled = !running;
            TxtThinkLoop.Enabled = !running;
            TxtTemp.Enabled = !running;
            TxtTopP.Enabled = !running;
            TxtTopK.Enabled = !running;
            CmbModel.Enabled = !running;
            CmbKv.Enabled = !running;
            CmbPle.Enabled = !running;
            CmbVision.Enabled = !running;
            CmbGpuMode.Enabled = !running;
            CmbReason.Enabled = !running;
            ChkRequestLines.Enabled = !running;
            btnBrowseDir.Enabled = !running;
            btnBrowseModel.Enabled = !running;
        }
    }

    /// <summary>The desktop-corner monitor: a dark dashboard styled after the
    /// basalt server's own — tracked captions, hairline rules, an oversized cream
    /// decode figure over an area-filled sparkline, a blue slot line — with the
    /// Claude Code launcher (folder · browse · launch · advanced) in one horizontal
    /// row to the right of the hero, plus an endpoint row and a muted monospace
    /// footer mirroring the newest server line. No log view — errors are buffered and surfaced only
    /// on an unexpected non-zero exit. Stays on top (TopMost) and remembers its
    /// window position.</summary>
    internal sealed class MainForm : Form
    {
        AdvancedForm _adv;
        Sparkline _spark;

        Label lblStatus, lblSub, lblUptime;
        Label lblTpsBig, lblPrefillVal, lblTokVal, lblCtxVal, lblReqVal;
        CtxBar _ctxBar;
        PillMeter _mCpu, _mGpu, _mVram, _mRam;
        Label lblModel, lblEndpoint;
        Label lblFooter, lblHeart;
        RoundedButton btnToggle, btnAdvanced, btnCldBrowse, btnCldLaunch, btnOpen;
        ListCombo cmbCldDir;

        Process _proc;
        bool _running;
        bool _stopping;
        bool _ready;
        bool _endpointShown;
        DateTime _procStart;
        DateTime _lastLiveAt = DateTime.MinValue;
        double _liveTotal;
        int _totalOutput;
        int _requests;
        int _lastCtx = -1;   // prompt tokens of the latest done line; -1 = no request yet
        int _slotCount = 1;
        string _openUrl;

        int _saveX = int.MinValue, _saveY = int.MinValue;

        readonly List<string> _cldHistory = new List<string>();
        readonly List<string> _errBuf = new List<string>();
        readonly Timer _tick = new Timer();

        // liveness windows: "generating" persists this long after the last live line;
        // the sparkline drops to idle sooner so the graph stays honest between requests
        const double LiveStatusSec = 15;
        const double LiveSampleSec = 4;

        public MainForm()
        {
            Text = "SaltLauncher";
            ClientSize = new Size(860, 387);
            MinimumSize = new Size(860, 370);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font(Fonts.Sans, 9f);
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            TopMost = true;   // corner monitor: stays visible over other windows
            Load += delegate { Ui.DarkTitleBar(this); };
            Activated += delegate { Ui.DarkTitleBar(this); };

            // Load application icon
            try
            {
                Icon = LoadAppIcon();
            }
            catch
            {
                // Icon load failed - continue without custom icon
            }

            _adv = new AdvancedForm();

            // ---- row 0: CPU · GPU · VRAM · RAM — capsule usage meters in the reference
            // style: name and percentage inside at the left, accent fill over a
            // dark track ----
            _mCpu = new PillMeter("CPU", Theme.Orange);
            _mGpu = new PillMeter("GPU", Theme.Amber);
            _mVram = new PillMeter("VRAM", Theme.SlotInk);
            _mRam = new PillMeter("RAM", Theme.Green);
            var pnlMeters = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, BackColor = Theme.Bg };
            pnlMeters.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            for (int i = 0; i < 4; i++)
                pnlMeters.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25f));
            // TLP gives children their preferred size unless they dock: the
            // meters must fill their cell or they lay out as 0×0
            _mCpu.Dock = DockStyle.Fill;
            _mGpu.Dock = DockStyle.Fill;
            _mVram.Dock = DockStyle.Fill;
            _mRam.Dock = DockStyle.Fill;
            _mCpu.Margin = new Padding(0, 0, 4, 0);
            _mGpu.Margin = new Padding(0, 0, 4, 0);
            _mVram.Margin = new Padding(0, 0, 4, 0);
            _mRam.Margin = new Padding(0);
            pnlMeters.Controls.Add(_mCpu, 0, 0);
            pnlMeters.Controls.Add(_mGpu, 1, 0);
            pnlMeters.Controls.Add(_mVram, 2, 0);
            pnlMeters.Controls.Add(_mRam, 3, 0);

            // ---- row 1: ✳ SaltLauncher ······························ status ----
            var pnlHeader = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
            var iconStar = new StarIcon { Location = new Point(1, 8) };
            var lblTitle = Ui.Lbl("SaltLauncher", new Font(Fonts.Sans, 11.5f, FontStyle.Bold), Theme.Text);
            lblTitle.Location = new Point(22, 5);
            lblStatus = new Label
            {
                Text = "stopped",
                AutoSize = false,
                Dock = DockStyle.Right,
                Width = 130,
                Font = new Font(Fonts.MonoMed, 9.5f),
                ForeColor = Theme.Muted,
                BackColor = Theme.Bg,
                TextAlign = ContentAlignment.MiddleRight,
                Padding = new Padding(0, 0, 2, 0),
            };
            pnlHeader.Controls.Add(lblStatus);
            pnlHeader.Controls.Add(iconStar);
            pnlHeader.Controls.Add(lblTitle);

            // ---- row 2: model name [Start/Stop] — the toggle rides beside the
            // name, left-packed like the basalt dashboard's Unload pill ----
            lblModel = new Label
            {
                Text = "",
                AutoSize = true,
                Font = new Font(Fonts.MonoMed, 10f),
                ForeColor = Theme.Text,
                BackColor = Theme.Bg,
                TextAlign = ContentAlignment.MiddleLeft,
                Margin = new Padding(0, 3, 0, 0),
            };
            btnToggle = new RoundedButton("Start basalt", Theme.Green, Theme.Green);
            btnToggle.Margin = new Padding(9, 1, 0, 0);
            var pnlModel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, BackColor = Theme.Bg };
            pnlModel.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            pnlModel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pnlModel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pnlModel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            pnlModel.Controls.Add(lblModel, 0, 0);
            pnlModel.Controls.Add(btnToggle, 1, 0);
            var pnlRuleTop = Ui.Rule();

            // ---- row 4: hero figure — the basalt dashboard's oversized cream number ----
            lblTpsBig = Ui.Lbl("—", new Font(Fonts.MonoMed, 48f), Theme.Muted);
            lblTpsBig.Margin = new Padding(0);
            var lblUnit = Ui.Lbl("tok/s", new Font(Fonts.Mono, 11f), Theme.Muted);
            lblUnit.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            lblUnit.Margin = new Padding(6, 0, 0, 19);
            // Four columns: the figure, its unit, a spacer, and the launcher row
            // pinned to the right edge — the dead space beside the hero is where the
            // folder/launch/advanced controls live now (see pnlLauncher below).
            var pnlHero = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, BackColor = Theme.Bg };
            pnlHero.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            pnlHero.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pnlHero.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pnlHero.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            pnlHero.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 500));
            pnlHero.Controls.Add(lblTpsBig, 0, 0);
            pnlHero.Controls.Add(lblUnit, 1, 0);

            // ---- row 5: 1 slot · busy (steel blue, as the basalt dashboard) ······················ up 00:31:18 ----
            lblSub = new Label
            {
                Text = "",
                AutoSize = false,
                Dock = DockStyle.Fill,
                Font = new Font(Fonts.Mono, 9f),
                ForeColor = Theme.SlotInk,
                BackColor = Theme.Bg,
                TextAlign = ContentAlignment.MiddleLeft,
                Margin = new Padding(0),
            };
            lblUptime = Ui.Lbl("", new Font(Fonts.Mono, 9f), Theme.Muted);
            lblUptime.Margin = new Padding(0);
            var pnlSub = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.Bg };
            pnlSub.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            pnlSub.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            pnlSub.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pnlSub.Controls.Add(lblSub, 0, 0);
            pnlSub.Controls.Add(lblUptime, 1, 0);

            // ---- row 6: throughput sparkline ----
            _spark = new Sparkline { Dock = DockStyle.Fill };
            var pnlRuleMid = Ui.Rule();

            // ---- row 9: PREFILL last request ···························· value ----
            var lblPrefillCap = new TrackedLabel("PREFILL", Ui.SectionCap, Theme.Muted);
            lblPrefillCap.Margin = new Padding(0, 2, 0, 0);
            var lblPrefillSub = Ui.Lbl("last request", new Font(Fonts.Mono, 9f), Theme.SlotInk);
            lblPrefillSub.Margin = new Padding(6, 2, 0, 0);
            lblPrefillVal = new Label
            {
                Text = "—",
                AutoSize = false,
                Dock = DockStyle.Fill,
                Font = new Font(Fonts.MonoMed, 10f),
                ForeColor = Theme.Text,
                BackColor = Theme.Bg,
                TextAlign = ContentAlignment.MiddleRight,
                Margin = new Padding(8, 0, 0, 0),
            };
            var pnlPrefill = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, BackColor = Theme.Bg };
            pnlPrefill.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            pnlPrefill.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pnlPrefill.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pnlPrefill.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            pnlPrefill.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pnlPrefill.Controls.Add(lblPrefillCap, 0, 0);
            pnlPrefill.Controls.Add(lblPrefillSub, 1, 0);
            pnlPrefill.Controls.Add(lblPrefillVal, 3, 0);

            // ---- row 10: used tokens ··························· context ··························· requests ----
            var lblTokCap = Ui.Lbl("used tokens", Ui.FieldCap, Theme.Muted);
            lblTokCap.Margin = new Padding(0, 6, 0, 0);
            // Cream is the hero figure's ink and only the hero's. A second cream
            // number sitting beside a white one in the same row reads as a bug.
            lblTokVal = Ui.Lbl("0", new Font(Fonts.MonoMed, 12.5f), Theme.Text);
            lblTokVal.Margin = new Padding(6, 0, 0, 0);
            // context — the latest request's prompt size against the window the
            // Advanced window configures ("Ctx:"). The fill bar under it spans
            // these two columns only, so the fill reads as this ratio and not as
            // a rule under the whole row.
            var lblCtxCap = Ui.Lbl("context", Ui.FieldCap, Theme.Muted);
            lblCtxCap.Margin = new Padding(0, 6, 0, 0);
            lblCtxVal = Ui.Lbl("—", new Font(Fonts.MonoMed, 12.5f), Theme.Text);
            lblCtxVal.Margin = new Padding(6, 0, 0, 0);
            _ctxBar = new CtxBar { Dock = DockStyle.Fill, Margin = new Padding(0) };
            var lblReqCap = Ui.Lbl("requests", Ui.FieldCap, Theme.Muted);
            lblReqCap.Margin = new Padding(16, 6, 0, 0);
            lblReqVal = Ui.Lbl("0", new Font(Fonts.MonoMed, 12.5f), Theme.Text);
            lblReqVal.Margin = new Padding(6, 0, 0, 0);
            var pnlTok = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 7, RowCount = 2, BackColor = Theme.Bg };
            pnlTok.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            pnlTok.RowStyles.Add(new RowStyle(SizeType.Absolute, 8f));
            pnlTok.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pnlTok.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pnlTok.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            pnlTok.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pnlTok.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pnlTok.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pnlTok.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pnlTok.Controls.Add(lblTokCap, 0, 0);
            pnlTok.Controls.Add(lblTokVal, 1, 0);
            pnlTok.Controls.Add(lblCtxCap, 3, 0);
            pnlTok.Controls.Add(lblCtxVal, 4, 0);
            pnlTok.Controls.Add(lblReqCap, 5, 0);
            pnlTok.Controls.Add(lblReqVal, 6, 0);
            pnlTok.Controls.Add(_ctxBar, 3, 1);
            pnlTok.SetColumnSpan(_ctxBar, 2);

            // ---- hero row right: folder · browse · launch · advanced in one
            // horizontal row beside the decode figure ----
            cmbCldDir = new ListCombo();
            cmbCldDir.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            cmbCldDir.Margin = new Padding(12, 31, 0, 0);
            btnCldBrowse = new RoundedButton("…", Theme.Muted, Theme.BtnBorder);
            btnCldBrowse.Margin = new Padding(6, 32, 0, 0);
            btnCldLaunch = new RoundedButton("Launch claude", Theme.Orange, Theme.Orange);
            btnCldLaunch.Margin = new Padding(10, 32, 0, 0);
            btnAdvanced = new RoundedButton("Advanced…", Theme.Text, Theme.BtnBorder);
            btnAdvanced.Margin = new Padding(10, 32, 0, 0);
            var pnlLauncher = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, BackColor = Theme.Bg };
            pnlLauncher.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            pnlLauncher.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            pnlLauncher.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pnlLauncher.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pnlLauncher.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pnlLauncher.Controls.Add(cmbCldDir, 0, 0);
            pnlLauncher.Controls.Add(btnCldBrowse, 1, 0);
            pnlLauncher.Controls.Add(btnCldLaunch, 2, 0);
            pnlLauncher.Controls.Add(btnAdvanced, 3, 0);
            pnlHero.Controls.Add(pnlLauncher, 3, 0);

            // ---- row 11: endpoint ······································· open ----
            lblEndpoint = new Label
            {
                Text = "not running",
                AutoSize = false,
                Dock = DockStyle.Fill,
                AutoEllipsis = true,
                Font = new Font(Fonts.Mono, 8.5f),
                ForeColor = Theme.Muted,
                BackColor = Theme.Bg,
                TextAlign = ContentAlignment.MiddleLeft,
                Margin = new Padding(0),
            };
            btnOpen = new RoundedButton("open", Theme.Muted, Theme.BtnBorder);
            btnOpen.Enabled = false;
            btnOpen.Margin = new Padding(6, 0, 0, 0);
            var pnlEndpoint = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.Bg };
            pnlEndpoint.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            pnlEndpoint.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            pnlEndpoint.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pnlEndpoint.Controls.Add(lblEndpoint, 0, 0);
            pnlEndpoint.Controls.Add(btnOpen, 1, 0);

            // ---- rule: the monitor block above, the endpoint · footer chrome below.
            // Without it the two halves read as one undifferentiated column. ----
            var pnlRule = Ui.Rule();

            // ---- row 12: last server line ··········································· ♥ ----
            // The basalt dashboard closes with one monospace line of raw server log;
            // this mirrors the newest non-error line. Error lines stay in the silent
            // buffer and never reach the footer.
            lblFooter = new Label
            {
                Text = "",
                AutoSize = false,
                Dock = DockStyle.Fill,
                AutoEllipsis = true,
                Font = new Font(Fonts.Mono, 8.5f),
                ForeColor = Theme.Muted,
                BackColor = Theme.Bg,
                TextAlign = ContentAlignment.MiddleLeft,
                Margin = new Padding(0),
            };
            // ♥ (U+2665) sits outside the Geist latin subset — a system face keeps the glyph
            lblHeart = Ui.Lbl("♥", new Font("Segoe UI", 9f), Theme.Muted);
            lblHeart.Margin = new Padding(8, 0, 0, 0);
            var pnlFooter = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.Bg };
            pnlFooter.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            pnlFooter.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            pnlFooter.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pnlFooter.Controls.Add(lblFooter, 0, 0);
            pnlFooter.Controls.Add(lblHeart, 1, 0);

            // ---- root ----
            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 13,
                BackColor = Theme.Bg,
                Padding = new Padding(14, 6, 14, 4),
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));  // usage meters
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));  // header
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));  // model · toggle
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 5));   // rule
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 86));  // hero · launcher
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 21));  // sub · uptime
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));  // sparkline
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 5));   // rule
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));  // prefill
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));  // tokens + context bar
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 5));   // rule
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 27));  // endpoint
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 21));  // footer line
            root.Controls.Add(pnlMeters, 0, 0);
            root.Controls.Add(pnlHeader, 0, 1);
            root.Controls.Add(pnlModel, 0, 2);
            root.Controls.Add(pnlRuleTop, 0, 3);
            root.Controls.Add(pnlHero, 0, 4);
            root.Controls.Add(pnlSub, 0, 5);
            root.Controls.Add(_spark, 0, 6);
            root.Controls.Add(pnlRuleMid, 0, 7);
            root.Controls.Add(pnlPrefill, 0, 8);
            root.Controls.Add(pnlTok, 0, 9);
            root.Controls.Add(pnlRule, 0, 10);
            root.Controls.Add(pnlEndpoint, 0, 11);
            root.Controls.Add(pnlFooter, 0, 12);
            Controls.Add(root);

            // ---- wiring ----
            LoadSettings();
            if (_saveX != int.MinValue)
            {
                StartPosition = FormStartPosition.Manual;
                Left = _saveX;
                Top = _saveY;
                Rectangle va = SystemInformation.VirtualScreen;
                if (Left < va.Left - Width + 90 || Left > va.Right - 90 ||
                    Top < va.Top - 70 || Top > va.Bottom - 70)
                    StartPosition = FormStartPosition.CenterScreen;
            }
            PopulateModels();
            cmbCldDir.SetItems(_cldHistory.ToArray());
            UpdateModelName();
            UpdatePreview();

            _adv.Changed += delegate { UpdatePreview(); SaveSettings(); };
            _adv.TxtDir.TextChanged += delegate { PopulateModels(); };
            _adv.CmbModel.TextChanged += delegate { UpdateModelName(); };
            cmbCldDir.TextChanged += delegate { SaveSettings(); };
            Move += delegate
            {
                if (WindowState == FormWindowState.Normal)
                {
                    _saveX = Left;
                    _saveY = Top;
                }
            };

            btnToggle.Click += ToggleBasalt;
            btnAdvanced.Click += delegate { _adv.ShowDialog(this); };
            btnCldBrowse.Click += delegate
            {
                using (var dlg = new FolderBrowserDialog())
                {
                    dlg.Description = "Pick the project folder to run claude in";
                    string cur = cmbCldDir.Text.Trim();
                    if (cur.Length > 0 && Directory.Exists(cur)) dlg.SelectedPath = cur;
                    if (dlg.ShowDialog(this) == DialogResult.OK) cmbCldDir.Text = dlg.SelectedPath;
                }
            };
            btnCldLaunch.Click += LaunchClaude;
            btnOpen.Click += delegate
            {
                if (_openUrl == null) return;
                try
                {
                    Process.Start(new ProcessStartInfo(_openUrl) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    MessageBox.Show("Cannot open " + _openUrl + ":\n" + ex.Message, "SaltLauncher",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };
            _tick.Interval = 1000;
            _tick.Tick += Tick;
            _tick.Enabled = true;
            SysInfo.StartGpuPoll();
            FormClosing += FormClosing_Handler;
        }

        void SetStatus(string word, Color color, string sub)
        {
            if (lblStatus.Text != word)
            {
                lblStatus.Text = word;
                lblStatus.ForeColor = color;
            }
            if (lblSub.Text != sub) lblSub.Text = sub;
        }

        string SlotWord()
        {
            return _slotCount == 1 ? "1 slot" : _slotCount + " slots";
        }

        void StyleToggle(bool running)
        {
            Color c = running ? Theme.Red : Theme.Green;
            btnToggle.Text = running ? "Stop basalt" : "Start basalt";
            btnToggle.Ink = c;
            btnToggle.BorderInk = c;
        }

        // ---- model / path helpers ----

        void PopulateModels()
        {
            string current = _adv.CmbModel.Text;
            string dir = _adv.TxtDir.Text.Trim();
            var models = new List<string>();
            try
            {
                if (Directory.Exists(dir))
                {
                    string modelsDir = Path.Combine(dir, "models");
                    if (Directory.Exists(modelsDir))
                    {
                        string[] files = Directory.GetFiles(modelsDir, "*.basalt", SearchOption.AllDirectories);
                        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                        int n = 0;
                        foreach (string f in files)
                        {
                            if (n++ >= 200) break;
                            models.Add(RelativeTo(f, dir));
                        }
                    }
                }
            }
            catch { }
            _adv.CmbModel.SetItems(models.ToArray());
            if (current.Length > 0) _adv.CmbModel.Text = current;
        }

        static string RelativeTo(string path, string dir)
        {
            try
            {
                string full = Path.GetFullPath(path);
                string root = Path.GetFullPath(dir);
                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    string rel = full.Substring(root.Length).TrimStart('\\');
                    if (rel.Length > 0) return rel;
                }
            }
            catch { }
            return path;
        }

        static string DeriveModelName(string model)
        {
            if (model == null) return "";
            model = model.Trim();
            if (model.Length == 0) return "";
            try { return Path.GetFileNameWithoutExtension(model); }
            catch { return model; }
        }

        void UpdateModelName()
        {
            lblModel.Text = DeriveModelName(_adv.CmbModel.Text);
        }

        string ResolveModelPath()
        {
            string model = _adv.CmbModel.Text.Trim();
            return Path.IsPathRooted(model) ? model : Path.Combine(_adv.TxtDir.Text.Trim(), model);
        }

        string ResolveExePath()
        {
            return Path.Combine(_adv.TxtDir.Text.Trim(), "bin", "basalt.exe");
        }

        List<string> BuildArgs()
        {
            var args = new List<string>();
            args.Add("serve");
            args.Add(ResolveModelPath());
            string maxCtx = _adv.TxtMaxCtx.Text.Trim();
            int ctxNum;
            if (maxCtx.Length > 0 && int.TryParse(maxCtx, out ctxNum) && ctxNum > 0)
            {
                args.Add("--max-context");
                args.Add(maxCtx);
            }
            string kv = _adv.CmbKv.Text.Trim();
            if (kv.Length > 0) { args.Add("--kv"); args.Add(kv); }
            string ple = _adv.CmbPle.Text.Trim();
            if (ple.Length > 0) { args.Add("--ple-io"); args.Add(ple); }
            // reasoning + sampling, in the advised flag order; a blank field (or
            // a value that does not parse) drops the flag, as everywhere else here
            string reason = _adv.CmbReason.Text.Trim();
            if (reason.Length > 0) { args.Add("--reasoning-effort"); args.Add(reason); }
            string rb = _adv.TxtReasonBudget.Text.Trim();
            int rbN;
            if (rb.Length > 0 && int.TryParse(rb, out rbN) && rbN > 0)
            { args.Add("--reasoning-budget-tokens"); args.Add(rb); }
            string tl = _adv.TxtThinkLoop.Text.Trim();
            int tlN;
            if (tl.Length > 0 && int.TryParse(tl, out tlN) && tlN > 0)
            { args.Add("--thinking-loop-tokens"); args.Add(tl); }
            string temp = _adv.TxtTemp.Text.Trim();
            double tempV;
            if (temp.Length > 0 && double.TryParse(temp, NumberStyles.Float, CultureInfo.InvariantCulture, out tempV))
            { args.Add("--temperature"); args.Add(temp); }
            string topp = _adv.TxtTopP.Text.Trim();
            double toppV;
            if (topp.Length > 0 && double.TryParse(topp, NumberStyles.Float, CultureInfo.InvariantCulture, out toppV))
            { args.Add("--top-p"); args.Add(topp); }
            string topk = _adv.TxtTopK.Text.Trim();
            int topkN;
            if (topk.Length > 0 && int.TryParse(topk, out topkN) && topkN > 0)
            { args.Add("--top-k"); args.Add(topk); }
            string vision = _adv.CmbVision.Text.Trim();
            if (vision.Length > 0) { args.Add("--vision"); args.Add(vision); }
            string host = _adv.TxtHost.Text.Trim();
            if (host.Length > 0) { args.Add("--host"); args.Add(host); }
            string port = _adv.TxtPort.Text.Trim();
            if (port.Length > 0) { args.Add("--port"); args.Add(port); }
            string gpu = _adv.TxtGpu.Text.Trim();
            if (gpu.Length > 0) { args.Add("--gpu"); args.Add(gpu); }
            string gpuMode = _adv.CmbGpuMode.Text.Trim();
            if (gpuMode.Length > 0) { args.Add("--gpu-mode"); args.Add(gpuMode); }
            if (_adv.ChkRequestLines.Checked) args.Add("--request-lines");
            args.AddRange(TokenizeArgs(_adv.TxtExtra.Text));
            return args;
        }

        static string Quote(string a)
        {
            return a.IndexOf(' ') >= 0 ? "\"" + a + "\"" : a;
        }

        static List<string> TokenizeArgs(string s)
        {
            var result = new List<string>();
            if (s == null) return result;
            var cur = new StringBuilder();
            bool inQuote = false;
            bool has = false;
            foreach (char c in s)
            {
                if (c == '"') { inQuote = !inQuote; has = true; }
                else if (!inQuote && (c == ' ' || c == '\t'))
                {
                    if (has) { result.Add(cur.ToString()); cur.Length = 0; has = false; }
                }
                else { cur.Append(c); has = true; }
            }
            if (has) result.Add(cur.ToString());
            return result;
        }

        void UpdatePreview()
        {
            try
            {
                var sb = new StringBuilder();
                sb.Append(Quote(ResolveExePath()));
                List<string> args = BuildArgs();
                foreach (string a in args) sb.Append(' ').Append(Quote(a));
                _adv.CmdText = sb.ToString();
            }
            catch { }
        }

        // ---- settings ----

        static string SettingsPath()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string dir = Path.Combine(appData, "SaltLauncher");
            // One-time migration: settings used to live under the app's old
            // "SaltLauncer" folder; carry them over so the rename does not
            // orphan a configured install.
            try
            {
                string old = Path.Combine(appData, "SaltLauncer");
                if (!Directory.Exists(dir) && Directory.Exists(old))
                    Directory.Move(old, dir);
            }
            catch { }
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            return Path.Combine(dir, "settings.ini");
        }

        static string AppDir()
        {
            return Path.GetDirectoryName(Application.ExecutablePath) ?? ".";
        }

        // Window icon: embedded resource first (build.bat embeds app-icon.ico as
        // SaltLauncher.app-icon.ico), side-by-side file as fallback for dev builds.
        // Shared with the Advanced window so both title bars carry it.
        internal static Icon LoadAppIcon()
        {
            using (Stream s = System.Reflection.Assembly.GetExecutingAssembly()
                                           .GetManifestResourceStream("SaltLauncher.app-icon.ico"))
            {
                if (s != null) return new Icon(s);
            }
            string iconPath = Path.Combine(AppDir(), "app-icon.ico");
            if (File.Exists(iconPath)) return new Icon(iconPath);
            return null;
        }

        void LoadSettings()
        {
            try
            {
                string path = SettingsPath();
                if (!File.Exists(path)) return;
                var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string line in File.ReadAllLines(path))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0) kv[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }
                if (kv.ContainsKey("dir")) _adv.TxtDir.Text = kv["dir"];
                if (kv.ContainsKey("model")) _adv.CmbModel.Text = kv["model"];
                if (kv.ContainsKey("maxctx")) _adv.TxtMaxCtx.Text = kv["maxctx"];
                if (kv.ContainsKey("host")) _adv.TxtHost.Text = kv["host"];
                if (kv.ContainsKey("port")) _adv.TxtPort.Text = kv["port"];
                if (kv.ContainsKey("gpu")) _adv.TxtGpu.Text = kv["gpu"];
                if (kv.ContainsKey("extra")) _adv.TxtExtra.Text = kv["extra"];
                // A key missing from an older settings.ini leaves the advised
                // default in the field — the defaults ship in the constructor.
                if (kv.ContainsKey("reason")) _adv.CmbReason.Text = kv["reason"];
                if (kv.ContainsKey("reasonbudget")) _adv.TxtReasonBudget.Text = kv["reasonbudget"];
                if (kv.ContainsKey("thinkloop")) _adv.TxtThinkLoop.Text = kv["thinkloop"];
                if (kv.ContainsKey("temp")) _adv.TxtTemp.Text = kv["temp"];
                if (kv.ContainsKey("topp")) _adv.TxtTopP.Text = kv["topp"];
                if (kv.ContainsKey("topk")) _adv.TxtTopK.Text = kv["topk"];
                // The option lists are editable fields now, so a saved value
                // lands in the field as-is — there is no item set to miss.
                if (kv.ContainsKey("kv")) _adv.CmbKv.Text = kv["kv"];
                if (kv.ContainsKey("ple")) _adv.CmbPle.Text = kv["ple"];
                if (kv.ContainsKey("vision")) _adv.CmbVision.Text = kv["vision"];
                if (kv.ContainsKey("gpumode")) _adv.CmbGpuMode.Text = kv["gpumode"];
                bool requestLines;
                if (kv.ContainsKey("requestlines") && bool.TryParse(kv["requestlines"], out requestLines))
                    _adv.ChkRequestLines.Checked = requestLines;
                if (kv.ContainsKey("cldkey")) _adv.TxtApiKey.Text = kv["cldkey"];
                if (kv.ContainsKey("cldtoken")) _adv.TxtAuthToken.Text = kv["cldtoken"];
                if (kv.ContainsKey("cldargs")) _adv.TxtCldExtra.Text = kv["cldargs"];
                if (kv.ContainsKey("cldacw")) _adv.TxtAcWindow.Text = kv["cldacw"];
                if (kv.ContainsKey("cldmot")) _adv.TxtMaxOut.Text = kv["cldmot"];
                if (kv.ContainsKey("clddir")) cmbCldDir.Text = kv["clddir"];
                if (kv.ContainsKey("cldhist"))
                {
                    foreach (string d in kv["cldhist"].Split('|'))
                    {
                        string t = d.Trim();
                        if (t.Length > 0) _cldHistory.Add(t);
                    }
                    while (_cldHistory.Count > 10) _cldHistory.RemoveAt(_cldHistory.Count - 1);
                }
                int wx, wy;
                if (kv.ContainsKey("winx") && kv.ContainsKey("weny") &&
                    int.TryParse(kv["winx"], out wx) && int.TryParse(kv["weny"], out wy))
                {
                    _saveX = wx;
                    _saveY = wy;
                }
            }
            catch { }
        }

        void SaveSettings()
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("dir=" + _adv.TxtDir.Text.Trim());
                sb.AppendLine("model=" + _adv.CmbModel.Text);
                sb.AppendLine("maxctx=" + _adv.TxtMaxCtx.Text.Trim());
                sb.AppendLine("host=" + _adv.TxtHost.Text.Trim());
                sb.AppendLine("port=" + _adv.TxtPort.Text.Trim());
                sb.AppendLine("gpu=" + _adv.TxtGpu.Text.Trim());
                sb.AppendLine("extra=" + _adv.TxtExtra.Text);
                sb.AppendLine("reason=" + _adv.CmbReason.Text);
                sb.AppendLine("reasonbudget=" + _adv.TxtReasonBudget.Text.Trim());
                sb.AppendLine("thinkloop=" + _adv.TxtThinkLoop.Text.Trim());
                sb.AppendLine("temp=" + _adv.TxtTemp.Text.Trim());
                sb.AppendLine("topp=" + _adv.TxtTopP.Text.Trim());
                sb.AppendLine("topk=" + _adv.TxtTopK.Text.Trim());
                sb.AppendLine("kv=" + _adv.CmbKv.Text);
                sb.AppendLine("ple=" + _adv.CmbPle.Text);
                sb.AppendLine("vision=" + _adv.CmbVision.Text);
                sb.AppendLine("gpumode=" + _adv.CmbGpuMode.Text);
                sb.AppendLine("requestlines=" + (_adv.ChkRequestLines.Checked ? "true" : "false"));
                sb.AppendLine("cldkey=" + _adv.TxtApiKey.Text.Trim());
                sb.AppendLine("cldtoken=" + _adv.TxtAuthToken.Text.Trim());
                sb.AppendLine("cldargs=" + _adv.TxtCldExtra.Text);
                sb.AppendLine("cldacw=" + _adv.TxtAcWindow.Text.Trim());
                sb.AppendLine("cldmot=" + _adv.TxtMaxOut.Text.Trim());
                sb.AppendLine("clddir=" + cmbCldDir.Text.Trim());
                sb.AppendLine("cldhist=" + string.Join("|", _cldHistory.ToArray()));
                if (_saveX != int.MinValue)
                {
                    sb.AppendLine("winx=" + _saveX.ToString(CultureInfo.InvariantCulture));
                    sb.AppendLine("weny=" + _saveY.ToString(CultureInfo.InvariantCulture));
                }
                File.WriteAllText(SettingsPath(), sb.ToString());
            }
            catch { }
        }

        void AddCldHistory(string dir)
        {
            _cldHistory.RemoveAll(delegate(string d)
            {
                return string.Equals(d, dir, StringComparison.OrdinalIgnoreCase);
            });
            _cldHistory.Insert(0, dir);
            while (_cldHistory.Count > 10) _cldHistory.RemoveAt(_cldHistory.Count - 1);
            cmbCldDir.SetItems(_cldHistory.ToArray());
        }

        // ---- basalt process ----

        void ToggleBasalt(object sender, EventArgs e)
        {
            if (_running) StopBasalt(true);
            else StartBasalt();
        }

        void StartBasalt()
        {
            if (_running) return;
            string exe = ResolveExePath();
            string dir = _adv.TxtDir.Text.Trim();
            string model = ResolveModelPath();
            if (!File.Exists(exe))
            {
                MessageBox.Show("basalt.exe not found:\n" + exe, "SaltLauncher",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!File.Exists(model))
            {
                MessageBox.Show("Model file not found:\n" + model, "SaltLauncher",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var psi = new ProcessStartInfo();
            psi.FileName = exe;
            psi.WorkingDirectory = Directory.Exists(dir) ? dir : AppDir();
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
            List<string> args = BuildArgs();
            var argSb = new StringBuilder();
            foreach (string a in args)
            {
                if (argSb.Length > 0) argSb.Append(' ');
                argSb.Append(Quote(a));
            }
            psi.Arguments = argSb.ToString();

            try
            {
                _proc = new Process();
                _proc.StartInfo = psi;
                _proc.EnableRaisingEvents = true;
                _proc.OutputDataReceived += Output_Line;
                _proc.ErrorDataReceived += Error_Line;
                _proc.Exited += Proc_Exited;
                _proc.Start();
                _proc.BeginOutputReadLine();
                _proc.BeginErrorReadLine();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Failed to start basalt:\n" + ex.Message, "SaltLauncher",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            _running = true;
            _stopping = false;
            _ready = false;
            _endpointShown = false;
            _openUrl = null;
            _procStart = DateTime.Now;
            _totalOutput = 0;
            _requests = 0;
            _lastCtx = -1;
            _slotCount = 1;
            _lastLiveAt = DateTime.MinValue;
            _liveTotal = 0;
            lock (_errBuf) _errBuf.Clear();
            StyleToggle(true);
            _adv.SetRunning(true);
            SetStatus("starting…", Theme.Amber, "loading model…");
            lblUptime.Text = "up 00:00:00";
            SetHero(0);
            lblPrefillVal.Text = "—";
            UpdateCtxFigure(-1);
            lblTokVal.Text = "0";
            lblReqVal.Text = "0";
            lblEndpoint.Text = "waiting for the server…";
            lblFooter.Text = "";
            btnOpen.Enabled = false;
            _spark.Reset();
            SaveSettings();
        }

        void StopBasalt(bool userRequested)
        {
            if (!_running || _proc == null) return;
            _stopping = userRequested;
            try
            {
                var psi = new ProcessStartInfo("taskkill", "/F /T /PID " + _proc.Id);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                try { _proc.Kill(); }
                catch { NoteError("[launcher] stop failed: " + ex.Message); }
            }
        }

        void Proc_Exited(object sender, EventArgs e)
        {
            int code = -1;
            try { code = _proc.ExitCode; }
            catch { }
            bool stopping = _stopping;
            BeginInvoke((MethodInvoker)delegate
            {
                _running = false;
                StyleToggle(false);
                _adv.SetRunning(false);
                if (stopping) SetStatus("stopped", Theme.Muted, "");
                else if (code == 0) SetStatus("exited (0)", Theme.Muted, "");
                else SetStatus("exited (" + code + ")", Theme.Red, "");
                lblUptime.Text = "";
                SetHero(0);
                lblPrefillVal.Text = "—";
                UpdateCtxFigure(-1);
                lblEndpoint.Text = "not running";
                btnOpen.Enabled = false;
                _spark.Reset();
                _proc = null;
                if (!stopping && code != 0)
                {
                    string msg = "basalt exited with code " + code;
                    string[] errs;
                    lock (_errBuf) errs = _errBuf.ToArray();
                    if (errs.Length > 0) msg += "\n\n" + string.Join(Environment.NewLine, errs);
                    MessageBox.Show(this, msg, "SaltLauncher", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            });
        }

        // ---- claude code ----

        void LaunchClaude(object sender, EventArgs e)
        {
            string dir = cmbCldDir.Text.Trim();
            if (dir.Length == 0 || !Directory.Exists(dir))
            {
                MessageBox.Show("Folder not found:\n" + dir, "SaltLauncher",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!_running)
            {
                DialogResult r = MessageBox.Show(this,
                    "basalt is not running.\nclaude would have no server to talk to.\n\nLaunch anyway?",
                    "SaltLauncher", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return;
            }
            string host = _adv.TxtHost.Text.Trim();
            if (host.Length == 0 || host == "0.0.0.0" || host == "*") host = "127.0.0.1";
            string port = _adv.TxtPort.Text.Trim();
            if (port.Length == 0) port = "8080";
            string ctx = _adv.TxtMaxCtx.Text.Trim();
            if (ctx.Length == 0) ctx = "153600";
            string cldModel = DeriveModelName(_adv.CmbModel.Text);
            if (cldModel.Length == 0)
            {
                MessageBox.Show(this,
                    "Pick a basalt model in Advanced first —\nthe claude model name is derived from it.",
                    "SaltLauncher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            string apiKey = _adv.TxtApiKey.Text.Trim();
            string authToken = _adv.TxtAuthToken.Text.Trim();

            var psi = new ProcessStartInfo();
            psi.FileName = "cmd.exe";
            psi.WorkingDirectory = dir;
            // UseShellExecute opens a real console window; the env vars are set inside
            // that cmd session itself (set "VAR=" deletes a variable — an empty
            // api key / auth token field clears it, so a signed-in account key
            // can't shadow the server).
            psi.UseShellExecute = true;
            var sets = new List<string> {
                "set \"ANTHROPIC_BASE_URL=http://" + host + ":" + port + "\"",
                "set \"ANTHROPIC_AUTH_TOKEN=" + authToken + "\"",
                "set \"ANTHROPIC_API_KEY=" + apiKey + "\"",
                "set \"CLAUDE_CODE_MAX_CONTEXT_TOKENS=" + ctx + "\"",
            };
            // The two window knobs are optional: a blank field drops the variable
            // so claude keeps its own tuned defaults.
            string acw = _adv.TxtAcWindow.Text.Trim();
            string mot = _adv.TxtMaxOut.Text.Trim();
            if (acw.Length > 0) sets.Add("set \"CLAUDE_CODE_AUTO_COMPACT_WINDOW=" + acw + "\"");
            if (mot.Length > 0) sets.Add("set \"CLAUDE_CODE_MAX_OUTPUT_TOKENS=" + mot + "\"");
            psi.Arguments = "/k " + string.Join(" && ", sets.ToArray()) +
                " && claude --model " + Quote(cldModel);
            foreach (string a in TokenizeArgs(_adv.TxtCldExtra.Text))
                psi.Arguments += " " + Quote(a);
            try
            {
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not launch claude:\n" + ex.Message, "SaltLauncher",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            AddCldHistory(dir);
            SaveSettings();
        }

        // ---- log handling ----

        void Output_Line(object sender, DataReceivedEventArgs e)
        {
            if (e.Data == null) return;
            string line = e.Data;
            ParsedLine p = BasaltLog.Parse(line);
            if (p != null) HandleParsed(p, line);
            else if (BasaltLog.IsErrorLine(line)) NoteError(line);
            // the footer mirrors the newest non-error line, basalt-dashboard style;
            // error lines stay in the silent buffer
            if (!BasaltLog.IsErrorLine(line)) ShowFooterLine(line);
        }

        void ShowFooterLine(string line)
        {
            string text = BasaltLog.StripAnsi(line).TrimEnd();
            if (text.Length == 0) return;
            BeginInvoke((MethodInvoker)delegate { lblFooter.Text = text; });
        }

        void Error_Line(object sender, DataReceivedEventArgs e)
        {
            if (e.Data == null) return;
            NoteError(e.Data);
        }

        void NoteError(string line)
        {
            line = BasaltLog.StripAnsi(line);
            lock (_errBuf)
            {
                _errBuf.Add(line);
                while (_errBuf.Count > 6) _errBuf.RemoveAt(0);
            }
        }

        void HandleParsed(ParsedLine p, string raw)
        {
            switch (p.Kind)
            {
                case LineKind.Done:
                    _totalOutput += p.Generated;
                    _requests++;
                    _lastCtx = p.PromptTokens;
                    int tokens = _totalOutput;
                    int reqs = _requests;
                    int ctx = _lastCtx;
                    string pf = p.HasPrefill
                        ? p.PrefillTps.ToString("N0", CultureInfo.InvariantCulture) + " t/s"
                        : "—";
                    BeginInvoke((MethodInvoker)delegate
                    {
                        lblTokVal.Text = tokens.ToString("N0", CultureInfo.InvariantCulture);
                        lblReqVal.Text = reqs.ToString(CultureInfo.InvariantCulture);
                        lblPrefillVal.Text = pf;
                        UpdateCtxFigure(ctx);
                    });
                    break;
                case LineKind.Live:
                    _lastLiveAt = DateTime.Now;
                    if (p.LiveSlots != null && p.LiveSlots.Count > 0) _slotCount = p.LiveSlots.Count;
                    if (p.HasTotal)
                    {
                        _liveTotal = p.TotalTps;
                        double tps = _liveTotal;
                        BeginInvoke((MethodInvoker)delegate { SetHero(tps); });
                    }
                    break;
                case LineKind.Ready:
                    BeginInvoke((MethodInvoker)delegate
                    {
                        _ready = true;
                        _endpointShown = true;
                        SetStatus("ready · idle", Theme.Green, SlotWord() + " · idle");
                        _openUrl = p.StatsUrl ?? p.Url;
                        if (p.Url != null) lblEndpoint.Text = p.Url;
                        btnOpen.Enabled = _openUrl != null;
                    });
                    break;
                case LineKind.Network:
                    BeginInvoke((MethodInvoker)delegate
                    {
                        if (!_endpointShown && p.Url != null)
                        {
                            _endpointShown = true;
                            lblEndpoint.Text = p.Url;
                        }
                    });
                    break;
                default:
                    if (BasaltLog.IsErrorLine(raw)) NoteError(raw);
                    break;
            }
        }

        // basalt emits "total 0t/s" on the live line between requests, and an
        // oversized cream zero reads as a broken dashboard rather than an idle one.
        // Zero therefore means "no figure", drawn in secondary ink like every other
        // placeholder. Cream stays reserved for a real throughput number.
        void SetHero(double tps)
        {
            bool live = tps > 0;
            string text = live ? tps.ToString("0.#", CultureInfo.InvariantCulture) : "—";
            Color ink = live ? Theme.Cream : Theme.Muted;
            if (lblTpsBig.Text != text || lblTpsBig.ForeColor != ink)
            {
                lblTpsBig.Text = text;
                lblTpsBig.ForeColor = ink;
            }
        }

        // The context figure: the latest done request's prompt size against the
        // window basalt was started with. The denominator reads the Advanced
        // window's max-context field, which is locked while basalt runs, so it
        // cannot drift from the --max-context basalt was given; a blank or
        // invalid value falls back to the launcher default, parsed exactly as
        // BuildArgs parses it. A per-request figure like prefill: reset to "—"
        // between runs. The value always wears Text ink — only the bar beneath
        // it takes a status colour.
        void UpdateCtxFigure(int used)
        {
            if (used >= 0)
            {
                int max = MaxCtxTokens();
                lblCtxVal.Text = Ui.K(used) + " / " + Ui.K(max);
                _ctxBar.HasValue = true;
                _ctxBar.Used = used;
                _ctxBar.Max = max;
            }
            else
            {
                lblCtxVal.Text = "—";
                _ctxBar.HasValue = false;
            }
            _ctxBar.Invalidate();
        }

        int MaxCtxTokens()
        {
            string s = _adv.TxtMaxCtx.Text.Trim();
            int n;
            if (s.Length > 0 && int.TryParse(s, out n) && n > 0) return n;
            return 153600;
        }

        // ---- dashboard tick ----

        void Tick(object sender, EventArgs e)
        {
            SysInfo.SampleCpuRam();
            _mCpu.SetValue(SysInfo.CpuPercent);
            _mGpu.SetValue(SysInfo.GpuPercent);
            _mVram.SetValue(SysInfo.VramPercent);
            _mRam.SetValue(SysInfo.RamPercent);
            if (_running)
            {
                TimeSpan up = DateTime.Now - _procStart;
                lblUptime.Text = string.Format("up {0:00}:{1:00}:{2:00}",
                    (int)up.TotalHours, up.Minutes, up.Seconds);
                double sinceLive = (DateTime.Now - _lastLiveAt).TotalSeconds;
                _spark.AddSample(sinceLive < LiveSampleSec ? _liveTotal : 0);
                SetHero(sinceLive < LiveStatusSec ? _liveTotal : 0);
                if (sinceLive < LiveStatusSec) SetStatus("generating", Theme.Orange, SlotWord() + " · busy");
                else if (_ready) SetStatus("ready · idle", Theme.Green, SlotWord() + " · idle");
                else SetStatus("starting…", Theme.Amber, "loading model…");
            }
            else
            {
                lblUptime.Text = "";
            }
        }

        void FormClosing_Handler(object sender, FormClosingEventArgs e)
        {
            if (_running && _proc != null)
            {
                DialogResult r = MessageBox.Show(this, "basalt is still running. Stop it and exit?",
                    "SaltLauncher", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
                StopBasalt(true);
                try { _proc.WaitForExit(5000); }
                catch { }
            }
            if (WindowState == FormWindowState.Normal)
            {
                _saveX = Left;
                _saveY = Top;
            }
            SysInfo.StopGpuPoll();
            SaveSettings();
        }
    }
}