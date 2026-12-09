using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace GameTestDriver
{
    // What the system reports for the cursor, as seen from outside the process.
    internal enum CursorKind
    {
        Arrow, Hand, IBeam, SizeAll, Wait, AppStarting, No, Cross, SizeNWSE, SizeNESW, SizeWE, SizeNS, UpArrow, Help,
        Custom,            // not a system cursor; the signature says which one
        CustomUnreadable,  // not a system cursor and GetIconInfo failed
        NoneNull,          // hCursor is NULL
        NoneHidden         // hCursor is set but the CURSOR_SHOWING flag is clear
    }

    // Signatures ("hot=16,16 size=32x32") get small integer ids; ids are shared by the sampler
    // thread (adds) and the main thread (reads), hence the lock.
    internal sealed class SigTable
    {
        private readonly List<string> names = new List<string>();
        private readonly Dictionary<string, int> ids = new Dictionary<string, int>();

        public int Id(string name)
        {
            lock (names)
            {
                if (ids.TryGetValue(name, out int id))
                    return id;
                id = names.Count;
                names.Add(name);
                ids[name] = id;
                return id;
            }
        }

        public string Name(int id)
        {
            lock (names)
                return id >= 0 && id < names.Count ? names[id] : "";
        }
    }

    // One reading of the system's cursor together with the walker's state at that moment.
    internal struct Sample
    {
        public double Ms;        // milliseconds since the program's clock started
        public int X, Y;
        public uint Flags;       // CURSORINFO.flags
        public long Handle;
        public CursorKind Kind;
        public int Sig;          // signature id for Custom, otherwise -1
        public int Region;       // region the walker is in, -1 for none
        public bool Held;        // this program holds the left button
        public double EventMs;   // time of the last region change, press or release
        public byte Phase;       // 0 calibration, 1 walk

        public bool Settled(double settleMs) => Ms - EventMs >= settleMs;
    }

    // Reads a signature for a handle. Handle values are reused by the system, sometimes within
    // a few milliseconds and with another image, so a cached signature is never trusted across
    // a transition: the signature is read again whenever the handle differs from the previous
    // sample's handle, and at least every RefreshMs while the same handle stays on screen.
    internal sealed class SigCache
    {
        public const double RefreshMs = 50;

        private readonly SigTable table;
        private readonly Func<long, string> reader;   // null means unreadable
        private long lastHandle = -1;
        private double lastReadMs;
        private bool lastUnreadable;
        private int lastSig = -1;
        public int Reads;

        public SigCache(SigTable table, Func<long, string> reader)
        {
            this.table = table;
            this.reader = reader;
        }

        public void Lookup(long handle, double nowMs, out CursorKind kind, out int sig)
        {
            if (handle != lastHandle || nowMs - lastReadMs >= RefreshMs)
            {
                Reads++;
                string s = reader(handle);
                lastHandle = handle;
                lastReadMs = nowMs;
                lastUnreadable = s == null;
                lastSig = s == null ? -1 : table.Id(s);
            }
            kind = lastUnreadable ? CursorKind.CustomUnreadable : CursorKind.Custom;
            sig = lastSig;
        }
    }

    // What the two image cursors look like on this machine, found before the walk.
    internal sealed class Calibration
    {
        public bool Ok;                                   // false: judge image regions by "any custom cursor"
        public HashSet<string> SigsA = new HashSet<string>();
        public HashSet<string> SigsB = new HashSet<string>();
        public string Note = "";

        public string Rule => Ok ? "calibrated signatures" : "any custom cursor";
    }

    internal sealed class Stretch
    {
        public double StartMs, EndMs;
        public int StartIndex, Count;
        public Want Wanted;
        public string Shown;
        public int Region;
        public int SettledSamples;
        public double Ms => EndMs - StartMs;
    }

    internal sealed class Result
    {
        public int Samples, Settled, Unsettled, UnsettledWrong;
        public double Seconds;
        public int[] SettledByWant = new int[4], MatchByWant = new int[4];
        public int Match;
        public int ArrowForImageSettled; public double ArrowForImageLongestMs; public int ArrowForImageStretches, ArrowForImage150;
        public double GapMeanMs, GapMaxMs; public int Gaps5, Gaps20;
        public int NullAll, NullSettled, NullStretches; public double NullLongestMs;
        public int HiddenAll, HiddenSettled, HiddenStretches; public double HiddenLongestMs;
        public List<Stretch> Wrong = new List<Stretch>();   // every wrong stretch, in time order
        public int Stuck500, Between150And499; public double LongestWrongMs;
        public Dictionary<string, int> Signatures = new Dictionary<string, int>();
        public string Rule;
    }

    internal static class Judge
    {
        public const double SettleMs = 120;

        internal static string F(double v, int digits = 1) => v.ToString("F" + digits, CultureInfo.InvariantCulture);

        // The cursor the page asks for: the region's kind, and while this program holds the
        // button on an image region the page swaps the two image cursors (CSS :active).
        internal static Want Wanted(IList<Region> regions, int region, bool held)
        {
            if (region < 0 || region >= regions.Count)
                return Want.None;
            Want k = regions[region].Kind;
            if (held && Regions.IsImage(k))
                return k == Want.ImageA ? Want.ImageB : Want.ImageA;
            return k;
        }

        internal static bool Matches(Want want, Sample s, Calibration cal, SigTable table)
        {
            switch (want)
            {
                case Want.None:
                    return true;
                case Want.Arrow:
                    return s.Kind == CursorKind.Arrow;
                default:
                    if (cal != null && cal.Ok)
                    {
                        if (s.Kind != CursorKind.Custom)
                            return false;
                        HashSet<string> set = want == Want.ImageA ? cal.SigsA : cal.SigsB;
                        return set.Contains(table.Name(s.Sig));
                    }
                    return s.Kind == CursorKind.Custom || s.Kind == CursorKind.CustomUnreadable;
            }
        }

        internal static string KindName(CursorKind k)
        {
            switch (k)
            {
                case CursorKind.NoneNull: return "none(null)";
                case CursorKind.NoneHidden: return "none(hidden)";
                case CursorKind.CustomUnreadable: return "custom(unreadable)";
                default: return k.ToString().ToLowerInvariant();
            }
        }

        internal static string Describe(Sample s, SigTable table) =>
            s.Kind == CursorKind.Custom ? "custom[" + table.Name(s.Sig) + "]" : KindName(s.Kind);

        internal struct Run { public int Start, Count; public double StartMs, EndMs; public double Ms => EndMs - StartMs; }

        // Maximal runs of consecutive samples for which pred holds. A run lasts from its first
        // sample to the first sample after it (the first "right" one); a run that reaches the
        // end of the data lasts to its last sample.
        internal static List<Run> Runs(IList<Sample> s, Func<int, bool> pred)
        {
            var runs = new List<Run>();
            int i = 0, n = s.Count;
            while (i < n)
            {
                if (!pred(i)) { i++; continue; }
                int start = i;
                while (i < n && pred(i)) i++;
                runs.Add(new Run { Start = start, Count = i - start, StartMs = s[start].Ms, EndMs = i < n ? s[i].Ms : s[i - 1].Ms });
            }
            return runs;
        }

        // The judging code of the harvest, and of the self test.
        internal static Result Evaluate(IList<Sample> s, IList<Region> regions, Calibration cal, SigTable table)
        {
            var r = new Result { Samples = s.Count, Rule = cal != null ? cal.Rule : "any custom cursor" };
            int n = s.Count;
            var want = new Want[n];
            var settled = new bool[n];
            var right = new bool[n];
            for (int i = 0; i < n; i++)
            {
                want[i] = Wanted(regions, s[i].Region, s[i].Held);
                settled[i] = s[i].Settled(SettleMs);
                right[i] = Matches(want[i], s[i], cal, table);
                if (settled[i]) r.Settled++;
                if (want[i] != Want.None)
                {
                    if (settled[i])
                    {
                        r.SettledByWant[(int)want[i]]++;
                        if (right[i]) { r.MatchByWant[(int)want[i]]++; r.Match++; }
                    }
                    else if (!right[i])
                        r.UnsettledWrong++;
                }
                if (s[i].Kind == CursorKind.Custom)
                {
                    string name = table.Name(s[i].Sig);
                    r.Signatures.TryGetValue(name, out int c);
                    r.Signatures[name] = c + 1;
                }
                if (s[i].Handle == 0) { r.NullAll++; if (settled[i]) r.NullSettled++; }
                if ((s[i].Flags & Native.CURSOR_SHOWING) == 0) { r.HiddenAll++; if (settled[i]) r.HiddenSettled++; }
                if (Regions.IsImage(want[i]) && s[i].Kind == CursorKind.Arrow && settled[i]) r.ArrowForImageSettled++;
            }
            r.Unsettled = n - r.Settled;
            r.Seconds = n > 1 ? (s[n - 1].Ms - s[0].Ms) / 1000.0 : 0;

            var afi = Runs(s, i => Regions.IsImage(want[i]) && s[i].Kind == CursorKind.Arrow);
            r.ArrowForImageStretches = afi.Count;
            r.ArrowForImageLongestMs = afi.Count == 0 ? 0 : afi.Max(x => x.Ms);
            r.ArrowForImage150 = afi.Count(x => x.Ms >= 150);
            // Sampler health: the spacing of the samples. A sampler that is slower than about
            // 2 ms cannot see single-frame effects, so the numbers must be read with these.
            for (int i = 1; i < n; i++)
            {
                double gap = s[i].Ms - s[i - 1].Ms;
                if (gap > r.GapMaxMs) r.GapMaxMs = gap;
                if (gap > 5) r.Gaps5++;
                if (gap > 20) r.Gaps20++;
            }
            r.GapMeanMs = n > 1 ? (s[n - 1].Ms - s[0].Ms) / (n - 1) : 0;
            var nul = Runs(s, i => s[i].Handle == 0);
            r.NullStretches = nul.Count;
            r.NullLongestMs = nul.Count == 0 ? 0 : nul.Max(x => x.Ms);
            var hid = Runs(s, i => (s[i].Flags & Native.CURSOR_SHOWING) == 0);
            r.HiddenStretches = hid.Count;
            r.HiddenLongestMs = hid.Count == 0 ? 0 : hid.Max(x => x.Ms);

            foreach (Run run in Runs(s, i => want[i] != Want.None && !right[i]))
            {
                var st = new Stretch
                {
                    StartMs = run.StartMs, EndMs = run.EndMs, StartIndex = run.Start, Count = run.Count,
                    Wanted = want[run.Start], Shown = Describe(s[run.Start], table), Region = s[run.Start].Region
                };
                for (int i = run.Start; i < run.Start + run.Count; i++)
                    if (settled[i]) st.SettledSamples++;
                r.Wrong.Add(st);
                if (st.Ms >= 500) r.Stuck500++;
                else if (st.Ms >= 150) r.Between150And499++;
                if (st.Ms > r.LongestWrongMs) r.LongestWrongMs = st.Ms;
            }
            return r;
        }

        private static string Share(int part, int whole) =>
            part + " of " + whole + " (" + (whole == 0 ? "n/a" : F(100.0 * part / whole, 2) + "%") + ")";

        // The result as "key: value" lines. originMs is the time of the walk's first sample.
        internal static List<string> Lines(Result r, SigTable table, double originMs)
        {
            var l = new List<string>();
            l.Add("samples: " + r.Samples);
            l.Add("settled-samples: " + r.Settled + " (settled = at least " + F(SettleMs, 0) + " ms after the last region change, press or release)");
            l.Add("unsettled-samples: " + r.Unsettled);
            l.Add("unsettled-wrong-samples: " + r.UnsettledWrong + " (not counted as wrong)");
            l.Add("seconds: " + F(r.Seconds, 2));
            l.Add("judging-rule: " + r.Rule);
            l.Add("match-settled: " + Share(r.Match, r.SettledByWant[1] + r.SettledByWant[2] + r.SettledByWant[3]));
            l.Add("match-arrow: " + Share(r.MatchByWant[(int)Want.Arrow], r.SettledByWant[(int)Want.Arrow]));
            l.Add("match-imageA: " + Share(r.MatchByWant[(int)Want.ImageA], r.SettledByWant[(int)Want.ImageA]));
            l.Add("match-imageB: " + Share(r.MatchByWant[(int)Want.ImageB], r.SettledByWant[(int)Want.ImageB]));
            l.Add("arrow-for-image-settled-samples: " + r.ArrowForImageSettled);
            l.Add("arrow-for-image-stretches: " + r.ArrowForImageStretches);
            l.Add("arrow-for-image-longest-ms: " + F(r.ArrowForImageLongestMs));
            l.Add("arrow-for-image-stretches-150ms-or-more: " + r.ArrowForImage150);
            l.Add("sample-interval-mean-ms: " + F(r.GapMeanMs, 2));
            l.Add("sample-interval-max-ms: " + F(r.GapMaxMs, 1));
            l.Add("sample-intervals-over-5ms: " + r.Gaps5);
            l.Add("sample-intervals-over-20ms: " + r.Gaps20);
            l.Add("no-cursor-null-handle-samples-all: " + r.NullAll);
            l.Add("no-cursor-null-handle-samples-settled: " + r.NullSettled);
            l.Add("no-cursor-null-handle-longest-ms: " + F(r.NullLongestMs));
            l.Add("no-cursor-null-handle-stretches: " + r.NullStretches);
            l.Add("no-cursor-flag-clear-samples-all: " + r.HiddenAll);
            l.Add("no-cursor-flag-clear-samples-settled: " + r.HiddenSettled);
            l.Add("no-cursor-flag-clear-longest-ms: " + F(r.HiddenLongestMs));
            l.Add("no-cursor-flag-clear-stretches: " + r.HiddenStretches);
            l.Add("wrong-stretches-total: " + r.Wrong.Count);
            l.Add("wrong-stretches-500ms-or-more: " + r.Stuck500);
            l.Add("wrong-stretches-150-499ms: " + r.Between150And499);
            l.Add("wrong-stretches-longest-ms: " + F(r.LongestWrongMs));
            int rank = 1;
            foreach (Stretch st in r.Wrong.OrderByDescending(x => x.Ms).Take(10))
                l.Add("wrong-stretch-" + rank++ + ": start-s=" + F((st.StartMs - originMs) / 1000.0, 3) + " ms=" + F(st.Ms) + " wanted=" + Regions.WantName(st.Wanted) + " shown=" + st.Shown);
            rank = 1;
            foreach (var kv in r.Signatures.OrderByDescending(x => x.Value))
                l.Add("signature-" + rank++ + ": " + kv.Key + " samples=" + kv.Value);
            if (r.Signatures.Count == 0)
                l.Add("signature-1: none seen");
            return l;
        }
    }
}
