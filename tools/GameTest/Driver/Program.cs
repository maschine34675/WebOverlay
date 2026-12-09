using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace GameTestDriver
{
    internal static class Program
    {
        private const string Usage =
@"GameTestDriver: watches the mouse cursor the system really shows while it drives the real pointer over one overlay window.

  GameTestDriver.exe selftest
  GameTestDriver.exe windows --process <name>
  GameTestDriver.exe observe --seconds <n> [--out <dir>]
  GameTestDriver.exe harvest --process <name> --title <window title> --scale <number> --regions ""<spec>"" --seconds <n>
                             [--clicks] [--one-in 12] [--hold-min 3] [--hold-max 24] [--seed 1] [--calibrate-seconds 1.5]
                             [--no-freeze] [--spin] [--out <dir>] --yes-real-input
  GameTestDriver.exe clicklag --seconds <n> [--at <x>,<y>] [--out <dir>] --yes-real-input

  <spec> is ""<name>:<kind>:<x>,<y>,<w>,<h>;..."" in CSS pixels relative to the client area; kind is imageA, imageB or arrow.
  Exit codes: 0 done, 2 usage, 3 guard stop, 4 target not found, 5 internal error.";

        private static int Main(string[] args)
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            Native.MakeDpiAware();

            var values = new Dictionary<string, string[]>
            {
                ["selftest"] = new string[0],
                ["windows"] = new[] { "--process" },
                ["observe"] = new[] { "--seconds", "--out" },
                ["harvest"] = Harvest.ValueNames,
                ["clicklag"] = ClickLag.ValueNames
            };
            var flags = new Dictionary<string, string[]>
            {
                ["selftest"] = new string[0],
                ["windows"] = new string[0],
                ["observe"] = new string[0],
                ["harvest"] = Harvest.FlagNames,
                ["clicklag"] = ClickLag.FlagNames
            };
            Options o = Options.Parse(args, values, flags, out string error);
            if (o == null)
            {
                Console.Error.WriteLine("error: " + error);
                Console.Error.WriteLine(Usage);
                return 2;
            }
            try
            {
                switch (o.Mode)
                {
                    case "selftest": return SelfTest.Run();
                    case "windows": return Windows(o);
                    case "observe": return Observe(o);
                    case "clicklag": return new ClickLag(o).Run();
                    default: return new Harvest(o).Run();
                }
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("internal error: " + e);
                return 5;
            }
        }

        private static int Windows(Options o)
        {
            string name = o.Get("--process");
            if (string.IsNullOrEmpty(name))
            {
                Console.Error.WriteLine("error: --process is required");
                Console.Error.WriteLine(Usage);
                return 2;
            }
            List<Guard.Win> found = Native.FindOverlayWindows(name);
            Console.WriteLine("process: " + name);
            Console.WriteLine("overlay-windows: " + found.Count);
            int i = 1;
            foreach (Guard.Win w in found)
            {
                Console.WriteLine("window-" + i++ + ": handle=" + Native.Hex(w.Hwnd) + " class=" + w.Class + " title='" + w.Title + "' visible=" + w.Visible + " pid=" + w.Pid
                    + " rect=" + w.Window + " client-origin=" + w.Client.L + "," + w.Client.T + " client-size=" + w.Client.Width + "x" + w.Client.Height + " ex-style=" + Native.ExStyleText(w.ExStyle));
            }
            Console.WriteLine("foreground: " + ForegroundEvent.Read(0));
            var sampler = new Sampler();
            var cache = new SigCache(sampler.Table, CursorReader.ReadSignature);
            if (CursorReader.Read(cache, Clock.Ms, out Sample s))
                Console.WriteLine("cursor: pos=" + s.X + "," + s.Y + " handle=0x" + s.Handle.ToString("X") + " kind=" + Describe(s, sampler.Table) + " showing=" + ((s.Flags & Native.CURSOR_SHOWING) != 0));
            else
                Console.WriteLine("cursor: GetCursorInfo failed");
            return found.Count == 0 ? 4 : 0;
        }

        private static string Describe(Sample s, SigTable t) => Judge.Describe(s, t);

        private static int Observe(Options o)
        {
            if (!o.Has("--seconds") || !Options.TryDouble(o.Get("--seconds"), out double seconds) || seconds <= 0 || seconds > 3600)
            {
                Console.Error.WriteLine("error: --seconds must be a number above 0 (at most 3600)");
                Console.Error.WriteLine(Usage);
                return 2;
            }
            string outDir = o.Get("--out");
            var table = new SigTable();
            var cache = new SigCache(table, CursorReader.ReadSignature);
            var lines = new List<string>();
            var counts = new Dictionary<string, int>();
            Native.HonourTimerResolution();
            Native.timeBeginPeriod(1);
            try
            {
                double t0 = Clock.Ms, end = t0 + seconds * 1000;
                long lastHandle = long.MinValue; uint lastFlags = uint.MaxValue; string lastDesc = null;
                int total = 0, failures = 0;
                while (Clock.Ms < end)
                {
                    double ms = Clock.Ms;
                    if (!CursorReader.Read(cache, ms, out Sample s)) { failures++; Thread.Sleep(1); continue; }
                    total++;
                    string desc = Judge.Describe(s, table);
                    counts.TryGetValue(desc, out int c);
                    counts[desc] = c + 1;
                    if (s.Handle != lastHandle || s.Flags != lastFlags || desc != lastDesc)
                    {
                        lastHandle = s.Handle; lastFlags = s.Flags; lastDesc = desc;
                        lines.Add("change: t-ms=" + Judge.F(ms - t0, 1) + " pos=" + s.X + "," + s.Y + " handle=0x" + s.Handle.ToString("X") + " kind=" + desc + " showing=" + ((s.Flags & Native.CURSOR_SHOWING) != 0));
                    }
                    Thread.Sleep(1);
                }
                lines.Add("samples: " + total);
                lines.Add("read-failures: " + failures);
                lines.Add("signature-reads: " + cache.Reads);
                int rank = 1;
                foreach (var kv in counts.OrderByDescending(x => x.Value))
                    lines.Add("kind-" + rank++ + ": " + kv.Key + " samples=" + kv.Value);
            }
            finally
            {
                Native.timeEndPeriod(1);
            }
            foreach (string l in lines) Console.WriteLine(l);
            if (outDir != null)
            {
                Directory.CreateDirectory(outDir);
                File.WriteAllLines(Path.Combine(outDir, "observe.txt"), lines, new UTF8Encoding(false));
            }
            return 0;
        }
    }
}
