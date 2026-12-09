using System;
using System.Collections.Generic;
using System.Globalization;

namespace GameTestDriver
{
    // The cursor the page asks for in a region (or None when the pointer is in no region).
    internal enum Want { None = 0, Arrow = 1, ImageA = 2, ImageB = 3 }

    internal sealed class Region
    {
        public string Name;
        public Want Kind;
        public int X, Y, W, H;   // CSS pixels, relative to the top-left of the client area
    }

    internal static class Regions
    {
        internal static bool IsImage(Want w) => w == Want.ImageA || w == Want.ImageB;

        internal static string WantName(Want w)
        {
            switch (w)
            {
                case Want.Arrow: return "arrow";
                case Want.ImageA: return "imageA";
                case Want.ImageB: return "imageB";
                default: return "none";
            }
        }

        // The contract: "<name>:<kind>:<x>,<y>,<w>,<h>;<name>:<kind>:<x>,<y>,<w>,<h>;..."
        // Names have no spaces, colons or semicolons; kind is imageA, imageB or arrow; the four
        // numbers are integers, x and y not negative, w and h positive. One trailing ';' is
        // tolerated. Returns null and an error text on bad input.
        internal static List<Region> Parse(string spec, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(spec))
            {
                error = "--regions is empty";
                return null;
            }
            var list = new List<Region>();
            var names = new HashSet<string>();
            string[] entries = spec.Split(';');
            for (int i = 0; i < entries.Length; i++)
            {
                string e = entries[i].Trim();
                if (e.Length == 0)
                {
                    if (i == entries.Length - 1 && i > 0)
                        continue;
                    error = "region " + (i + 1) + " is empty";
                    return null;
                }
                string[] parts = e.Split(':');
                if (parts.Length != 3)
                {
                    error = "region '" + e + "': expected <name>:<kind>:<x>,<y>,<w>,<h>";
                    return null;
                }
                string name = parts[0];
                if (name.Length == 0 || name.IndexOf(' ') >= 0)
                {
                    error = "region '" + e + "': the name must not be empty or contain spaces";
                    return null;
                }
                Want kind;
                switch (parts[1])
                {
                    case "imageA": kind = Want.ImageA; break;
                    case "imageB": kind = Want.ImageB; break;
                    case "arrow": kind = Want.Arrow; break;
                    default:
                        error = "region '" + e + "': unknown kind '" + parts[1] + "' (imageA, imageB or arrow)";
                        return null;
                }
                string[] nums = parts[2].Split(',');
                if (nums.Length != 4)
                {
                    error = "region '" + e + "': expected four numbers x,y,w,h";
                    return null;
                }
                var v = new int[4];
                for (int k = 0; k < 4; k++)
                {
                    if (!int.TryParse(nums[k].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out v[k]))
                    {
                        error = "region '" + e + "': '" + nums[k] + "' is not an integer";
                        return null;
                    }
                }
                if (v[0] < 0 || v[1] < 0 || v[2] <= 0 || v[3] <= 0)
                {
                    error = "region '" + e + "': x and y must not be negative, w and h must be positive";
                    return null;
                }
                if (v[0] > 100000 || v[1] > 100000 || v[2] > 100000 || v[3] > 100000)
                {
                    error = "region '" + e + "': values above 100000 are not plausible";
                    return null;
                }
                if (!names.Add(name))
                {
                    error = "region name '" + name + "' is used twice";
                    return null;
                }
                list.Add(new Region { Name = name, Kind = kind, X = v[0], Y = v[1], W = v[2], H = v[3] });
            }
            if (list.Count == 0)
            {
                error = "--regions holds no region";
                return null;
            }
            return list;
        }

        // CSS pixels times scale, plus the client origin, as a screen rectangle.
        internal static Guard.Rc ToScreen(Region r, double scale, int originX, int originY)
        {
            return new Guard.Rc(
                originX + (int)Math.Round(r.X * scale, MidpointRounding.AwayFromZero),
                originY + (int)Math.Round(r.Y * scale, MidpointRounding.AwayFromZero),
                originX + (int)Math.Round((r.X + r.W) * scale, MidpointRounding.AwayFromZero),
                originY + (int)Math.Round((r.Y + r.H) * scale, MidpointRounding.AwayFromZero));
        }
    }

    // Command line: "<mode> [--flag] [--name value]...". Only the names a mode knows are
    // accepted; anything else is a usage error.
    internal sealed class Options
    {
        public string Mode;
        public Dictionary<string, string> Values = new Dictionary<string, string>();
        public HashSet<string> Flags = new HashSet<string>();

        public bool Has(string name) => Values.ContainsKey(name) || Flags.Contains(name);
        public string Get(string name, string fallback = null) => Values.TryGetValue(name, out string v) ? v : fallback;

        internal static Options Parse(string[] args, Dictionary<string, string[]> valueNames, Dictionary<string, string[]> flagNames, out string error)
        {
            error = null;
            if (args.Length == 0)
            {
                error = "no mode given";
                return null;
            }
            var o = new Options { Mode = args[0] };
            if (!valueNames.ContainsKey(o.Mode))
            {
                error = "unknown mode '" + o.Mode + "'";
                return null;
            }
            var vals = new HashSet<string>(valueNames[o.Mode]);
            var flags = new HashSet<string>(flagNames[o.Mode]);
            for (int i = 1; i < args.Length; i++)
            {
                string a = args[i];
                if (flags.Contains(a))
                {
                    o.Flags.Add(a);
                }
                else if (vals.Contains(a))
                {
                    if (i + 1 >= args.Length)
                    {
                        error = a + " needs a value";
                        return null;
                    }
                    if (o.Values.ContainsKey(a))
                    {
                        error = a + " given twice";
                        return null;
                    }
                    o.Values[a] = args[++i];
                }
                else
                {
                    error = "unknown argument '" + a + "' for mode " + o.Mode;
                    return null;
                }
            }
            return o;
        }

        internal static bool TryDouble(string s, out double v) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && !double.IsNaN(v) && !double.IsInfinity(v);

        internal static bool TryInt(string s, out int v) =>
            int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out v);
    }
}
