using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace GameTestDriver
{
    // No windows, no input: hand-written sample sequences go through the same judging code
    // the harvest uses, and the guard's pure decision functions get fake values.
    internal static class SelfTest
    {
        private static int passed, failed;

        private static void Check(string name, bool ok, string detail = "")
        {
            if (ok) { passed++; Console.WriteLine("PASS " + name); }
            else { failed++; Console.WriteLine("FAIL " + name + (detail.Length > 0 ? ": " + detail : "")); }
        }

        private static readonly SigTable Table = new SigTable();
        private static readonly int SigA = Table.Id("hot=1,1 size=32x32");
        private static readonly int SigB = Table.Id("hot=2,2 size=48x48");

        private static List<Region> Regs() => new List<Region>
        {
            new Region { Name = "plain", Kind = Want.Arrow, X = 0, Y = 0, W = 10, H = 10 },
            new Region { Name = "boxA", Kind = Want.ImageA, X = 20, Y = 0, W = 10, H = 10 },
            new Region { Name = "boxB", Kind = Want.ImageB, X = 40, Y = 0, W = 10, H = 10 }
        };

        private static Calibration Cal() => new Calibration { Ok = true, SigsA = new HashSet<string> { Table.Name(SigA) }, SigsB = new HashSet<string> { Table.Name(SigB) } };

        // A sample one millisecond after the previous index.
        private static Sample S(double ms, int region, CursorKind kind, int sig = -1, bool held = false, double eventMs = 0, long? handle = null, uint flags = 1)
        {
            long h = handle ?? (kind == CursorKind.NoneNull ? 0 : kind == CursorKind.Custom ? 0x2000 + sig : 0x1001);
            return new Sample { Ms = ms, Region = region, Kind = kind, Sig = sig, Held = held, EventMs = eventMs, Handle = h, Flags = flags, Phase = 1 };
        }

        private static string Key(Result r, string key)
        {
            string line = Judge.Lines(r, Table, 0).FirstOrDefault(x => x.StartsWith(key + ": "));
            return line == null ? null : line.Substring(key.Length + 2);
        }

        internal static int Run()
        {
            Judging();
            Reuse();
            Parsing();
            Guarding();
            Arguments();
            Console.WriteLine("selftest: " + passed + " passed, " + failed + " failed");
            return failed == 0 ? 0 : 1;
        }

        private static void Judging()
        {
            // 1. a clean run: arrow, then image A, then image B, every sample as wanted
            var s = new List<Sample>();
            for (int seg = 0; seg < 3; seg++)
                for (int i = 0; i < 400; i++)
                    s.Add(seg == 0 ? S(seg * 400 + i, 0, CursorKind.Arrow, eventMs: 0)
                        : S(seg * 400 + i, seg, CursorKind.Custom, seg == 1 ? SigA : SigB, eventMs: seg * 400));
            Result r = Judge.Evaluate(s, Regs(), Cal(), Table);
            Check("clean run: 1200 samples, 840 settled, 840 right, no wrong stretch",
                r.Samples == 1200 && r.Settled == 840 && r.Match == 840 && r.Wrong.Count == 0 && r.NullAll == 0 && r.HiddenAll == 0 && r.ArrowForImageSettled == 0,
                r.Samples + "/" + r.Settled + "/" + r.Match + "/" + r.Wrong.Count);
            Check("clean run: split by wanted kind (280 each)", r.SettledByWant[1] == 280 && r.MatchByWant[1] == 280 && r.SettledByWant[2] == 280 && r.MatchByWant[2] == 280 && r.SettledByWant[3] == 280 && r.MatchByWant[3] == 280);
            Check("clean run: both signatures counted (400 samples each)", r.Signatures.Count == 2 && r.Signatures[Table.Name(SigA)] == 400 && r.Signatures[Table.Name(SigB)] == 400);

            // 2. arrow shown for an image of known length: 200 ms, 80 of them settled
            s = new List<Sample>();
            for (int i = 0; i < 300; i++)
                s.Add(i < 200 ? S(i, 1, CursorKind.Arrow) : S(i, 1, CursorKind.Custom, SigA));
            r = Judge.Evaluate(s, Regs(), Cal(), Table);
            Check("arrow for image: 80 settled samples, longest stretch 200 ms",
                r.ArrowForImageSettled == 80 && Math.Abs(r.ArrowForImageLongestMs - 200) < 0.001 && r.ArrowForImageStretches == 1,
                r.ArrowForImageSettled + " / " + r.ArrowForImageLongestMs);
            Check("arrow for image: one wrong stretch in the 150-499 ms class, none stuck, 100 of 180 settled right",
                r.Wrong.Count == 1 && r.Between150And499 == 1 && r.Stuck500 == 0 && r.SettledByWant[2] == 180 && r.MatchByWant[2] == 100,
                r.Wrong.Count + "/" + r.Between150And499 + "/" + r.Stuck500 + "/" + r.SettledByWant[2] + "/" + r.MatchByWant[2]);
            Check("arrow for image: the stretch starts with wanted imageA, shown arrow", r.Wrong.Count == 1 && r.Wrong[0].Wanted == Want.ImageA && r.Wrong[0].Shown == "arrow");

            // a stuck stretch of 600 ms lands in the 500 ms class
            s = new List<Sample>();
            for (int i = 0; i < 800; i++)
                s.Add(i < 600 ? S(i, 1, CursorKind.Arrow) : S(i, 1, CursorKind.Custom, SigA));
            r = Judge.Evaluate(s, Regs(), Cal(), Table);
            Check("stuck as the player sees it: a 600 ms stretch counts in the 500 ms class", r.Stuck500 == 1 && r.Between150And499 == 0 && Math.Abs(r.LongestWrongMs - 600) < 0.001);

            // 3. a NULL stretch of one sample, the showing flag set
            s = new List<Sample>();
            for (int i = 0; i < 300; i++)
                s.Add(i == 150 ? S(i, 0, CursorKind.NoneNull) : S(i, 0, CursorKind.Arrow));
            r = Judge.Evaluate(s, Regs(), Cal(), Table);
            Check("NULL handle for one sample: counted once, flag-clear untouched, one wrong stretch of 1 ms",
                r.NullAll == 1 && r.NullSettled == 1 && r.NullStretches == 1 && Math.Abs(r.NullLongestMs - 1) < 0.001 && r.HiddenAll == 0 && r.HiddenStretches == 0
                && r.Wrong.Count == 1 && Math.Abs(r.Wrong[0].Ms - 1) < 0.001,
                r.NullAll + "/" + r.NullSettled + "/" + r.NullStretches + "/" + r.NullLongestMs + "/" + r.HiddenAll);

            // NULL handle together with a clear flag, and a clear flag with a handle
            s = new List<Sample>();
            for (int i = 0; i < 300; i++)
            {
                if (i >= 100 && i < 103) s.Add(S(i, 0, CursorKind.NoneNull, flags: 0));
                else if (i >= 200 && i < 202) s.Add(S(i, 0, CursorKind.NoneHidden, handle: 0x1001, flags: 0));
                else s.Add(S(i, 0, CursorKind.Arrow));
            }
            r = Judge.Evaluate(s, Regs(), Cal(), Table);
            Check("no cursor: NULL handle (3 samples, one stretch of 3 ms) and flag clear (5 samples, two stretches) kept apart",
                r.NullAll == 3 && r.NullStretches == 1 && Math.Abs(r.NullLongestMs - 3) < 0.001 && r.HiddenAll == 5 && r.HiddenStretches == 2 && Math.Abs(r.HiddenLongestMs - 3) < 0.001,
                r.NullAll + "/" + r.NullStretches + "/" + r.NullLongestMs + "/" + r.HiddenAll + "/" + r.HiddenStretches + "/" + r.HiddenLongestMs);

            // 4. unsettled samples after a move are not counted as wrong (but the stretch is measured)
            s = new List<Sample>();
            for (int i = 0; i < 300; i++)
                s.Add(i < 100 ? S(i, 1, CursorKind.Arrow) : S(i, 1, CursorKind.Custom, SigA));
            r = Judge.Evaluate(s, Regs(), Cal(), Table);
            Check("unsettled samples after a move: no settled wrong sample, 100 unsettled wrong reported separately, stretch of 100 ms measured",
                r.ArrowForImageSettled == 0 && r.UnsettledWrong == 100 && r.SettledByWant[2] == 180 && r.MatchByWant[2] == 180 && r.Wrong.Count == 1 && Math.Abs(r.Wrong[0].Ms - 100) < 0.001 && r.Between150And499 == 0,
                r.ArrowForImageSettled + "/" + r.UnsettledWrong + "/" + r.Wrong.Count);

            // 5. a wrong stretch that spans a move
            s = new List<Sample>();
            for (int i = 0; i < 400; i++)
            {
                bool second = i >= 100;
                s.Add(i < 300 ? S(i, second ? 2 : 1, CursorKind.Arrow, eventMs: second ? 100 : 0) : S(i, 2, CursorKind.Custom, SigB, eventMs: 100));
            }
            r = Judge.Evaluate(s, Regs(), Cal(), Table);
            Check("wrong stretch spanning a move: one stretch of 300 ms, 80 settled samples, started as imageA",
                r.Wrong.Count == 1 && Math.Abs(r.Wrong[0].Ms - 300) < 0.001 && r.Wrong[0].SettledSamples == 80 && r.Wrong[0].Wanted == Want.ImageA && r.Between150And499 == 1,
                r.Wrong.Count + "/" + (r.Wrong.Count > 0 ? r.Wrong[0].Ms + "/" + r.Wrong[0].SettledSamples : ""));

            // 6b. the same handle value showing another signature is judged by the signature
            s = new List<Sample>();
            for (int i = 0; i < 350; i++)
                s.Add(S(i, 1, CursorKind.Custom, i >= 200 && i < 300 ? SigB : SigA, handle: 0x2000));
            r = Judge.Evaluate(s, Regs(), Cal(), Table);
            Check("same handle value, other signature: judged wrong by signature, stretch of 100 ms",
                r.Wrong.Count == 1 && Math.Abs(r.Wrong[0].Ms - 100) < 0.001 && r.Wrong[0].Shown == "custom[" + Table.Name(SigB) + "]",
                r.Wrong.Count + "");

            // 7. the :active swap
            Check("wanted cursor: swap while held on an image region only",
                Judge.Wanted(Regs(), 1, true) == Want.ImageB && Judge.Wanted(Regs(), 2, true) == Want.ImageA && Judge.Wanted(Regs(), 0, true) == Want.Arrow
                && Judge.Wanted(Regs(), 1, false) == Want.ImageA && Judge.Wanted(Regs(), -1, false) == Want.None);
            s = new List<Sample>();
            for (int i = 0; i < 300; i++) s.Add(S(i, 1, CursorKind.Custom, SigB, held: true));
            r = Judge.Evaluate(s, Regs(), Cal(), Table);
            Check("active swap: image B shown while holding on the image A region is right", r.Wrong.Count == 0 && r.SettledByWant[(int)Want.ImageB] == 180 && r.MatchByWant[(int)Want.ImageB] == 180);
            s = new List<Sample>();
            for (int i = 0; i < 300; i++) s.Add(S(i, 1, CursorKind.Custom, SigA, held: true));
            r = Judge.Evaluate(s, Regs(), Cal(), Table);
            Check("active swap: image A still shown while holding is wrong for the whole run", r.Wrong.Count == 1 && r.Match == 0 && r.SettledByWant[(int)Want.ImageB] == 180);

            // 8. calibration failed: any custom cursor is right for an image region
            var failedCal = new Calibration { Ok = false };
            s = new List<Sample>();
            for (int i = 0; i < 300; i++) s.Add(i < 200 ? S(i, 1, CursorKind.Custom, SigB) : S(i, 1, CursorKind.Arrow));
            r = Judge.Evaluate(s, Regs(), failedCal, Table);
            Check("calibration failed: any custom cursor counts for an image, the rule is named",
                r.Match == 80 && r.Wrong.Count == 1 && Key(r, "judging-rule") == "any custom cursor" && r.ArrowForImageSettled == 100,
                r.Match + "/" + r.Wrong.Count + "/" + Key(r, "judging-rule"));
            r = Judge.Evaluate(new List<Sample> { S(0, 1, CursorKind.Custom, SigA) }, Regs(), Cal(), Table);
            Check("calibrated rule is named", Key(r, "judging-rule") == "calibrated signatures");

            // the output is one "key: value" per line
            s = new List<Sample>();
            for (int i = 0; i < 300; i++) s.Add(i < 200 ? S(i, 1, CursorKind.Arrow) : S(i, 1, CursorKind.Custom, SigA));
            r = Judge.Evaluate(s, Regs(), Cal(), Table);
            var rx = new Regex("^[A-Za-z0-9-]+: .+");
            Check("summary lines all start with a stable key", Judge.Lines(r, Table, 0).All(x => rx.IsMatch(x)));
            Check("summary carries the longest-stretch list", Key(r, "wrong-stretch-1") != null && Key(r, "wrong-stretch-1").Contains("wanted=imageA") && Key(r, "wrong-stretch-1").Contains("shown=arrow"));
            Check("empty input is judged without error", Judge.Evaluate(new List<Sample>(), Regs(), Cal(), Table).Samples == 0);
        }

        private static void Reuse()
        {
            int reads = 0;
            string[] answers = { "hot=1,1 size=16x16", "hot=9,9 size=64x64", "hot=3,3 size=8x8" };
            var table = new SigTable();
            var cache = new SigCache(table, h => h == 66 ? null : answers[reads++ % answers.Length]);
            cache.Lookup(5, 0, out CursorKind k1, out int sig1);
            cache.Lookup(5, 20, out CursorKind k2, out int sig2);
            Check("signature cache: the same handle within 50 ms is read once", cache.Reads == 1 && sig1 == sig2 && k1 == CursorKind.Custom);
            cache.Lookup(5, 100, out _, out int sig3);
            Check("signature cache: the same handle is read again after 50 ms and may carry another signature", cache.Reads == 2 && sig3 != sig1 && table.Name(sig3) == "hot=9,9 size=64x64");
            cache.Lookup(6, 110, out _, out int sig6);
            cache.Lookup(5, 115, out _, out int sig5b);
            Check("signature cache: a handle coming back right after another one is read again (reuse within milliseconds)", cache.Reads == 4 && sig5b != sig3 && sig6 >= 0);
            string arrowSig = CursorReader.ReadSignature(Native.LoadCursor(IntPtr.Zero, new IntPtr(32512)).ToInt64());
            string handSig = CursorReader.ReadSignature(Native.LoadCursor(IntPtr.Zero, new IntPtr(32649)).ToInt64());
            Check("signature: a real cursor is read with a pixel hash, and arrow and hand differ (" + arrowSig + " / " + handSig + ")", arrowSig != null && arrowSig.Contains("px=") && !arrowSig.Contains("px=-") && arrowSig != handSig);
            Check("regions: values above 100000 are rejected", Regions.Parse("a:arrow:0,0,2147483647,10", out _) == null);
            cache.Lookup(66, 1300, out CursorKind ku, out int sigu);
            Check("signature cache: a handle GetIconInfo cannot read is custom(unreadable)", ku == CursorKind.CustomUnreadable && sigu == -1 && Judge.KindName(ku) == "custom(unreadable)");
        }

        private static void Parsing()
        {
            List<Region> ok = Regions.Parse("plain:arrow:0,0,10,10;boxA:imageA:20,0,30,40;boxB:imageB:60,5,30,40;", out string err);
            Check("regions: a good spec parses (3 regions, trailing ';' tolerated)", ok != null && ok.Count == 3 && ok[1].Kind == Want.ImageA && ok[2].X == 60 && ok[2].Y == 5 && ok[2].W == 30 && ok[2].H == 40 && err == null);
            string[] bad =
            {
                "", "   ", "a:arrow:0,0,10", "a:arrow:0,0,10,10,1", "a:hand:0,0,1,1", "a:arrow:0,0,x,1", "a:arrow:0,0,0,5", "a:arrow:0,0,5,-1", "a b:arrow:0,0,1,1",
                ":arrow:0,0,1,1", "a:arrow:-1,0,1,1", "a:arrow:1.5,0,1,1", "a:arrow", "a:arrow:0,0,1,1;a:imageA:5,5,1,1", "a:arrow:0,0,1,1;;b:imageA:5,5,1,1", ";", "a:arrow:0,0,1,1:extra"
            };
            foreach (string b in bad)
            {
                List<Region> res = Regions.Parse(b, out string e);
                Check("regions: bad input rejected: '" + b + "'", res == null && !string.IsNullOrEmpty(e), e ?? "accepted");
            }
            Guard.Rc sc = Regions.ToScreen(new Region { Name = "x", Kind = Want.Arrow, X = 10, Y = 10, W = 100, H = 50 }, 1.5, 100, 200);
            Check("regions: CSS pixels times scale plus client origin", sc.L == 115 && sc.T == 215 && sc.R == 265 && sc.B == 290, sc.ToString());
        }

        private static Guard.Win W() => new Guard.Win
        {
            Hwnd = new IntPtr(100), Exists = true, Visible = true, Class = "WebOverlayHudWindow", Title = "HUD", Pid = 7,
            Window = new Guard.Rc(90, 90, 510, 410), Client = new Guard.Rc(100, 100, 500, 400)
        };

        private static void Guarding()
        {
            Guard.Win e = W();
            var region = new Guard.Rc(150, 150, 250, 250);
            IntPtr me = new IntPtr(100);
            Check("guard press: all as it should be", Guard.CheckPress(e, W(), region, 200, 200, me) == null);
            Check("guard press: pointer outside the region", Guard.CheckPress(e, W(), region, 250, 200, me) != null && Guard.CheckPress(e, W(), region, 149, 200, me) != null);
            Check("guard press: another top-level window under the pointer", Guard.CheckPress(e, W(), region, 200, 200, new IntPtr(555)) != null && Guard.CheckPress(e, W(), region, 200, 200, IntPtr.Zero) != null);
            Guard.Win w;
            w = W(); w.Visible = false;
            Check("guard press: target no longer visible", Guard.CheckPress(e, w, region, 200, 200, me) != null);
            w = W(); w.Exists = false;
            Check("guard press: target gone", Guard.CheckPress(e, w, region, 200, 200, me) != null);
            w = W(); w.Title = "other";
            Check("guard press: title changed", Guard.CheckPress(e, w, region, 200, 200, me) != null);
            w = W(); w.Class = "WebOverlayWindow";
            Check("guard press: class changed", Guard.CheckPress(e, w, region, 200, 200, me) != null);
            w = W(); w.Pid = 8;
            Check("guard press: process id changed", Guard.CheckPress(e, w, region, 200, 200, me) != null);
            w = W(); w.Hwnd = new IntPtr(101);
            Check("guard press: handle changed", Guard.CheckPress(e, w, region, 200, 200, me) != null);
            Check("guard move: destination inside the client area", Guard.CheckMove(e, W(), 300, 300) == null && Guard.CheckMove(e, W(), 100, 100) == null && Guard.CheckMove(e, W(), 499, 399) == null);
            Check("guard move: destination outside (half-open edges)", Guard.CheckMove(e, W(), 500, 300) != null && Guard.CheckMove(e, W(), 300, 400) != null && Guard.CheckMove(e, W(), 99, 300) != null);
            w = W(); w.Client = new Guard.Rc(110, 100, 510, 400);
            Check("guard move: window moved", Guard.CheckMove(e, w, 300, 300) != null);
            w = W(); w.Client = new Guard.Rc(100, 100, 500, 300);
            Check("guard move: window resized", Guard.CheckMove(e, w, 300, 250) != null);
            w = W(); w.Visible = false;
            Check("guard move: target hidden", Guard.CheckMove(e, w, 300, 300) != null);
            string why = Guard.CheckPress(e, W(), region, 300, 200, me);
            Check("guard: the failure text names the values seen", why != null && why.Contains("300,200") && why.Contains("150,150,250,250"), why ?? "");
        }

        private static void Arguments()
        {
            var vals = new Dictionary<string, string[]> { ["harvest"] = Harvest.ValueNames, ["windows"] = new[] { "--process" }, ["selftest"] = new string[0] };
            var flags = new Dictionary<string, string[]> { ["harvest"] = Harvest.FlagNames, ["windows"] = new string[0], ["selftest"] = new string[0] };
            Options o = Options.Parse(new[] { "harvest", "--process", "x", "--clicks", "--seed", "5" }, vals, flags, out string err);
            Check("arguments: values and flags", o != null && o.Get("--process") == "x" && o.Has("--clicks") && o.Get("--seed") == "5");
            Check("arguments: unknown argument is an error", Options.Parse(new[] { "harvest", "--bogus" }, vals, flags, out _) == null);
            Check("arguments: missing value is an error", Options.Parse(new[] { "windows", "--process" }, vals, flags, out _) == null);
            Check("arguments: unknown mode and no mode are errors", Options.Parse(new[] { "dance" }, vals, flags, out _) == null && Options.Parse(new string[0], vals, flags, out _) == null);
            Check("arguments: numbers parse with the invariant culture", Options.TryDouble("1.5", out double d) && d == 1.5 && !Options.TryDouble("1,5x", out _) && !Options.TryInt("x", out _));
        }
    }
}
