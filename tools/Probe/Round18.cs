using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using WebOverlay;

// frame-blank: the frame documents that load nothing - an iframe without a
// source, one with src="about:blank", one built by script, srcdoc, and a frame
// a page empties again with src="about:blank" - in a page served from a
// virtual host (a real origin, https://probe.assets) and, as the reference, in
// a LoadHtml page (opaque origin). It separates the cases that cert-iframe
// (row 284) could not: an iframe to the SAME origin, to ANOTHER origin, and
// without any source, each in an overlay of its own so every warning the
// library writes belongs to exactly one scenario. Rows 288 onward of
// docs/FAULT-TESTS.md. No input, no pixels, no certificate.
//
// Labels: FB1.. are checks (PASS/FAIL) where the library makes a promise; a
// MEASUREMENT line is a behaviour of the browser the library neither promises
// nor changes.
//
// Counter-proofs that stay blocked: a frame to an origin nobody allowed, a
// frame to a data: URI, and the top level of the virtual-host page going to
// about:blank.
internal static partial class NewApi
{
    private sealed class FbRun
    {
        public string Id;
        public IWebOverlay Overlay;
        public volatile bool Loaded, Failed;
        private readonly List<JsonElement> messages = new List<JsonElement>();
        public List<string> Warnings = new List<string>();
        public string Where, Before;

        public void Add(JsonElement e) { lock (messages) messages.Add(e); }

        public List<JsonElement> Of(string type)
        {
            lock (messages) return messages.Where(m => str(m, "t") == type).ToList();
        }

        public bool Has(string type) => Of(type).Count > 0;

        public JsonElement Done => Of("done").FirstOrDefault();

        /// <summary>A field of the done message, or of the frame state s inside it.</summary>
        public string D(params string[] path)
        {
            JsonElement e = Done;
            foreach (string name in path)
            {
                if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out e))
                    return "<absent>";
            }
            return e.ValueKind == JsonValueKind.String ? e.GetString() : e.ToString();
        }

        /// <summary>What the frame documents posted to the parent (type@origin, in order).</summary>
        public string Inner => D("inner");

        public string FrameMsg(string type, string field)
        {
            JsonElement m = Of("msg").FirstOrDefault(x => x.TryGetProperty("d", out JsonElement d)
                && d.ValueKind == JsonValueKind.Object && str(d, "t") == type);
            if (m.ValueKind != JsonValueKind.Object)
                return "<none>";
            return str(m.GetProperty("d"), field);
        }

        public int BlockedBlank => Warnings.Count(w => w == "blocked navigation to about:blank.");

        public string WarningText => Warnings.Count == 0 ? "(none)" : string.Join(" ; ", Warnings);
    }

    private const string FbP = "https://probe.assets";
    private const string FbO = "https://other.assets";

    private const string FbChild = @"<!doctype html><meta charset=utf-8><body>child<script>
window.__marker = 'child';
parent.postMessage({ t: 'hello', origin: window.origin, href: location.href }, '*');
</script></body>";

    /// <summary>
    /// The parent page: the markup of the scenario, then a small harness
    /// (out, state, done) and the scenario's own script. state() reads the
    /// frame from the parent where the browser lets it (a same-origin or
    /// inherited-origin frame); a cross-origin frame answers THROWS there and
    /// speaks for itself with postMessage instead.
    /// </summary>
    private static string fbPage(string markup, string script) => @"<!doctype html><meta charset=utf-8><body style='background:#223;color:#fff'>
" + markup + @"
<script>
var P = '" + FbP + @"', O = '" + FbO + @"', T0 = Date.now();
function out(o) { o.ms = Date.now() - T0; try { window.overlay.send('fb', JSON.stringify(o)); } catch (x) { } }
function tryv(fn) { try { var v = fn(); return v === undefined ? 'undefined' : (v === null ? 'null' : v); } catch (e) { return 'THROWS(' + e.name + ')'; } }
var loads = 0, inner = [];
function watch(f) { f.addEventListener('load', function () { loads++; out({ t: 'load', n: loads, href: tryv(function () { return f.contentWindow.location.href; }) }); }); }
function state(f) {
  return { href: tryv(function () { return f.contentWindow.location.href; }),
           origin: tryv(function () { return f.contentWindow.origin; }),
           text: tryv(function () { var d = f.contentDocument; return !d ? 'no-access' : (d.body ? d.body.textContent : 'no-body'); }),
           marker: tryv(function () { return f.contentWindow.__marker || 'none'; }),
           loads: loads };
}
window.addEventListener('message', function (e) {
  if (e.data && e.data.t) { inner.push(e.data.t + '@' + e.origin); out({ t: 'msg', origin: e.origin, d: e.data }); }
});
function done(f, extra) { var o = { t: 'done', s: f ? state(f) : null, inner: inner.join(','), top: location.href }; if (extra) for (var k in extra) o[k] = extra[k]; out(o); }
" + script + @"
</script></body>";

    private static readonly string FbSrcdocContent =
        "<p>sd</p><script>window.__marker='srcdoc';parent.postMessage({t:'inner',origin:window.origin,href:location.href},'*')</script>";

    /// <summary>
    /// The top level of the page goes somewhere at 1.5 s; a heartbeat every
    /// 200 ms says whether its script keeps running and its messages keep
    /// arriving, and done at 3.5 s says where it is.
    /// </summary>
    private static string FbTopScript(string target) =>
        "var beats = 0; setInterval(function () { beats++; out({ t: 'beat', n: beats }); }, 200);"
        + " setTimeout(function () { try { location.href = " + target + "; } catch (e) { inner.push('threw:' + e.name); } }, 1500);"
        + " setTimeout(function () { done(null, { beats: beats }); }, 3500);";

    private static readonly Dictionary<string, string[]> FbScenarios = new Dictionary<string, string[]>
    {
        // ---- the three controls the task names: same origin, another origin, no source ----
        ["src-later-same"] = new[] { "<iframe id=f></iframe>",
            "var f = document.getElementById('f'); watch(f); f.src = P + '/child.html'; setTimeout(function () { done(f); }, 2500);" },
        ["src-later-other"] = new[] { "<iframe id=f></iframe>",
            "var f = document.getElementById('f'); watch(f); f.src = O + '/child.html'; setTimeout(function () { done(f); }, 2500);" },
        ["src-markup-same"] = new[] { "<iframe id=f src='" + FbP + "/child.html'></iframe>",
            "var f = document.getElementById('f'); watch(f); setTimeout(function () { done(f); }, 2500);" },
        ["src-markup-other"] = new[] { "<iframe id=f src='" + FbO + "/child.html'></iframe>",
            "var f = document.getElementById('f'); watch(f); setTimeout(function () { done(f); }, 2500);" },
        ["src-later-delay"] = new[] { "<iframe id=f></iframe>",
            "var f = document.getElementById('f'); watch(f); setTimeout(function () { f.src = P + '/child.html'; }, 800); setTimeout(function () { done(f); }, 3300);" },

        // ---- a frame the page fills itself ----
        ["nosrc-dom"] = new[] { "<iframe id=f></iframe>",
            "var f = document.getElementById('f'); watch(f); var before = state(f);"
            + " f.contentDocument.body.innerHTML = '<p>filled</p>'; f.contentWindow.__marker = 'dom';"
            + " setTimeout(function () { done(f, { before: before }); }, 1500);" },
        ["nosrc-write"] = new[] { "<iframe id=f></iframe>",
            "var f = document.getElementById('f'); watch(f); var d = f.contentDocument; d.open();"
            + " d.write('<p>written</p><script>window.__marker=\"write\";parent.postMessage({t:\"inner\",origin:window.origin,href:location.href},\"*\")<\\/script>'); d.close();"
            + " setTimeout(function () { done(f); }, 1500);" },
        ["nosrc-later-fill"] = new[] { "<iframe id=f></iframe>",
            "var f = document.getElementById('f'); watch(f);"
            + " setTimeout(function () { f.contentDocument.body.innerHTML = '<p>late</p>'; f.contentWindow.__marker = 'late'; }, 800);"
            + " setTimeout(function () { done(f); }, 2000);" },
        ["created-onload"] = new[] { "",
            "var f = document.createElement('iframe'), fired = 0;"
            + " f.addEventListener('load', function () { fired++; try { f.contentDocument.body.innerHTML = '<p>onload-filled</p>'; f.contentWindow.__marker = 'onload'; } catch (e) { } });"
            + " watch(f); document.body.appendChild(f); var sync = fired;"
            + " setTimeout(function () { done(f, { syncLoad: sync, fired: fired }); }, 1500);" },
        ["created-dom"] = new[] { "",
            "var f = document.createElement('iframe'); watch(f); document.body.appendChild(f);"
            + " f.contentDocument.body.innerHTML = '<p>created</p>'; f.contentWindow.__marker = 'created';"
            + " setTimeout(function () { done(f); }, 1500);" },
        ["src-blank"] = new[] { "<iframe id=f src='about:blank'></iframe>",
            "var f = document.getElementById('f'); watch(f);"
            + " f.contentDocument.body.innerHTML = '<p>blank-filled</p>'; f.contentWindow.__marker = 'blank';"
            + " setTimeout(function () { done(f); }, 1500);" },
        ["srcdoc"] = new[] { "<iframe id=f srcdoc=\"" + WebUtility.HtmlEncode(FbSrcdocContent) + "\"></iframe>",
            "var f = document.getElementById('f'); watch(f); setTimeout(function () { done(f); }, 2000);" },

        // ---- a frame that had a page and is emptied again ----
        ["clear-to-blank"] = new[] { "<iframe id=f src='" + FbP + "/child.html'></iframe>",
            "var f = document.getElementById('f'), cleared = false; watch(f);"
            + " window.addEventListener('message', function (e) { if (!cleared && e.data && e.data.t === 'hello') { cleared = true;"
            + "   setTimeout(function () { var was = state(f); f.src = 'about:blank'; setTimeout(function () { done(f, { was: was }); }, 1500); }, 100); } });"
            + " setTimeout(function () { if (!cleared) done(f, { noHello: true }); }, 6000);" },

        // ---- counter-proofs: these stay blocked ----
        ["foreign"] = new[] { "<iframe id=f></iframe>",
            "var f = document.getElementById('f'); watch(f); f.src = 'https://not-allowed.invalid/x.html'; setTimeout(function () { done(f); }, 2000);" },
        ["data"] = new[] { "<iframe id=f></iframe>",
            "var f = document.getElementById('f'); watch(f); f.src = 'data:text/html,<p>d</p>'; setTimeout(function () { done(f); }, 2000);" },
        ["top-blank"] = new[] { "", FbTopScript("'about:blank'") },
        ["top-srcdoc"] = new[] { "", FbTopScript("'about:srcdoc'") },
        ["top-foreign"] = new[] { "", FbTopScript("'https://not-allowed.invalid/x.html'") },
    };

    private static FbRun fbRun(string id, bool inline, string folder, string otherFolder)
    {
        string[] sc = FbScenarios[id];
        string html = fbPage(sc[0], sc[1]);
        var run = new FbRun { Id = (inline ? "L:" : "V:") + id };
        Program.ClearLog();
        run.Overlay = WebOverlays.Create("FrameBlank-" + (inline ? "L-" : "V-") + id, new OverlayOptions
        {
            Width = 360,
            Height = 240,
            RememberBounds = false,
            VirtualHosts = new[] { new VirtualHost("probe.assets", folder), new VirtualHost("other.assets", otherFolder) },
        });
        if (run.Overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        run.Overlay.PageLoaded += () => run.Loaded = true;
        run.Overlay.Failed += () => run.Failed = true;
        run.Overlay.ChannelMessage += (channel, payload) =>
        {
            if (channel != "fb") return;
            try { run.Add(JsonDocument.Parse(payload).RootElement.Clone()); }
            catch { }
        };
        if (inline)
            run.Overlay.LoadHtml(html);
        else
        {
            File.WriteAllText(Path.Combine(folder, id + ".html"), html);
            run.Overlay.Navigate(FbP + "/" + id + ".html");
        }
        if (id.StartsWith("top-"))
        {
            // Asked from outside before the page goes anywhere: the overlay
            // answers scripts on this page.
            wait(() => run.Has("beat") || run.Failed, 20000);
            string before = null;
            run.Overlay.ExecuteScript("location.href", r => before = r ?? "<null>");
            wait(() => before != null, 5000);
            run.Before = before ?? "<no answer>";
        }
        wait(() => run.Has("done") || run.Failed, id.StartsWith("top-") ? 6000 : 20000);
        Thread.Sleep(500);
        bool stillLoaded = run.Overlay.IsPageLoaded;
        if (id.StartsWith("top-"))
        {
            // Where the top level is now and whether its script still runs,
            // asked from outside: the page's own messages cannot say that.
            string where = null;
            run.Overlay.ExecuteScript("location.href", r => where = r ?? "<null>");
            wait(() => where != null, 5000);
            var beats = run.Of("beat");
            run.Where = where ?? "<no answer>";
            Console.WriteLine("TOP " + run.Id + ": ExecuteScript before " + run.Before + ", after " + run.Where + " | beats " + beats.Count
                + (beats.Count > 0 ? " (last at " + str(beats.Last(), "ms") + " ms)" : ""));
        }
        run.Warnings = Program.AllWarnings();
        Console.WriteLine("SCENARIO " + run.Id + ": done=" + (run.Has("done") ? run.Done.ToString() : "<none>")
            + " | loads=" + string.Join(",", run.Of("load").Select(l => str(l, "href")))
            + " | warnings=" + run.WarningText + " | pageLoaded=" + stillLoaded);
        run.Overlay.Dispose();
        Thread.Sleep(400);
        return run;
    }

    internal static void FrameBlank(string only = null)
    {
        string folder = Path.Combine(Path.GetTempPath(), "frame-blank-probe");
        string otherFolder = Path.Combine(Path.GetTempPath(), "frame-blank-probe-other");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(otherFolder);
        File.WriteAllText(Path.Combine(folder, "child.html"), FbChild);
        File.WriteAllText(Path.Combine(otherFolder, "child.html"), FbChild);
        Program.ClearLog();

        if (only != null)
        {
            // A subset for looking, not a row: the scenarios whose id starts
            // with the argument, printed, nothing judged.
            bool inlineOnly = only.StartsWith("L:");
            string prefix = inlineOnly ? only.Substring(2) : only;
            foreach (string id in FbScenarios.Keys.Where(k => k.StartsWith(prefix)))
                fbRun(id, inlineOnly, folder, otherFolder);
            Environment.Exit(0);
        }
        var v = new Dictionary<string, FbRun>();
        foreach (string id in FbScenarios.Keys)
            v[id] = fbRun(id, false, folder, otherFolder);
        var l = new Dictionary<string, FbRun>();
        foreach (string id in new[] { "src-later-same", "nosrc-dom", "nosrc-write", "created-onload", "srcdoc", "clear-to-blank" })
            l[id] = fbRun(id, true, folder, otherFolder);

        // ---- the cause: which frames meet the filter as about:blank, and how often ----
        var frameIds = FbScenarios.Keys.Where(k => !k.StartsWith("top-")).ToList();
        measured("FB0 [virtual host parent] warnings per scenario",
            string.Join("; ", frameIds.Select(k => k + "=" + v[k].BlockedBlank + (v[k].Warnings.Count > v[k].BlockedBlank ? " (+" + (v[k].Warnings.Count - v[k].BlockedBlank) + " other)" : ""))));
        measured("FB0b [LoadHtml parent] warnings per scenario",
            string.Join("; ", l.Keys.Select(k => k + "=" + l[k].Warnings.Count)));

        // ---- the frames load, whatever their source ----
        foreach (string id in new[] { "src-later-same", "src-markup-same", "src-later-delay" })
            check("FB1 [" + id + "] a same-origin frame loads: its page posted hello from " + FbP + " and the parent reads its marker",
                v[id].FrameMsg("hello", "origin") == FbP && v[id].D("s", "marker") == "child",
                "hello origin=" + v[id].FrameMsg("hello", "origin") + " marker=" + v[id].D("s", "marker"));
        foreach (string id in new[] { "src-later-other", "src-markup-other" })
            check("FB1 [" + id + "] a frame of another allowed origin loads: its page posted hello from " + FbO + " and the parent cannot read into it",
                v[id].FrameMsg("hello", "origin") == FbO && v[id].D("s", "href").StartsWith("THROWS"),
                "hello origin=" + v[id].FrameMsg("hello", "origin") + " href=" + v[id].D("s", "href"));

        // ---- no frame document that loads nothing is refused, so nothing is logged ----
        foreach (string id in frameIds)
        {
            bool counter = id == "foreign" || id == "data";
            int blankish = v[id].Warnings.Count(w => w == "blocked navigation to about:blank." || w == "blocked navigation to about:srcdoc.");
            check("FB2 [" + id + "] " + (counter
                    ? "the frame's about:blank is not refused: no warning about about:blank or about:srcdoc (the refusal of the target itself is FB8/FB9)"
                    : "the library refuses no navigation and logs no warning for the frame") + " (virtual-host parent)",
                counter ? blankish == 0 : v[id].Warnings.Count == 0, "warnings=" + v[id].WarningText);
        }

        // ---- a frame the page fills itself keeps what it was given ----
        Action<string, string, string> filled = (label, id, text) =>
            check(label + " [" + id + "] the frame the page filled keeps its content, is about:blank and has the page's origin",
                v[id].D("s", "text") == text && v[id].D("s", "href") == "about:blank" && v[id].D("s", "origin") == FbP,
                "text=" + v[id].D("s", "text") + " href=" + v[id].D("s", "href") + " origin=" + v[id].D("s", "origin") + " marker=" + v[id].D("s", "marker"));
        filled("FB3", "nosrc-dom", "filled");
        filled("FB3", "nosrc-later-fill", "late");
        filled("FB3", "created-dom", "created");
        filled("FB3", "src-blank", "blank-filled");
        check("FB4 [nosrc-write] document.write into the frame without a source: its script ran in the page's origin and posted to the parent; the content stayed",
            v["nosrc-write"].Inner.Contains("inner@" + FbP) && v["nosrc-write"].D("s", "marker") == "write" && v["nosrc-write"].D("s", "text").StartsWith("written"),
            "inner=" + v["nosrc-write"].Inner + " marker=" + v["nosrc-write"].D("s", "marker") + " text starts written=" + v["nosrc-write"].D("s", "text").StartsWith("written")
            + " href=" + v["nosrc-write"].D("s", "href"));
        check("FB5 [created-onload] a frame built by script fires load as it is inserted, and the handler that fills it on load ran",
            v["created-onload"].D("syncLoad") == "1" && v["created-onload"].D("s", "text") == "onload-filled",
            "syncLoad=" + v["created-onload"].D("syncLoad") + " fired=" + v["created-onload"].D("fired") + " text=" + v["created-onload"].D("s", "text"));
        measured("FB5b load events seen by the parent", string.Join("; ", frameIds.Select(k => k + "=" + v[k].D("s", "loads"))));

        // ---- srcdoc ----
        check("FB6 [srcdoc] a srcdoc frame shows its content: its script ran as about:srcdoc in the page's origin and posted to the parent",
            v["srcdoc"].FrameMsg("inner", "href") == "about:srcdoc" && v["srcdoc"].FrameMsg("inner", "origin") == FbP && v["srcdoc"].D("s", "marker") == "srcdoc",
            "inner href=" + v["srcdoc"].FrameMsg("inner", "href") + " origin=" + v["srcdoc"].FrameMsg("inner", "origin") + " marker=" + v["srcdoc"].D("s", "marker") + " text=" + v["srcdoc"].D("s", "text"));

        // ---- a frame emptied again ----
        check("FB7 [clear-to-blank] a frame that had a page and gets src = 'about:blank' is emptied: about:blank, the child's marker gone",
            v["clear-to-blank"].D("was", "marker") == "child" && v["clear-to-blank"].D("s", "href") == "about:blank" && v["clear-to-blank"].D("s", "marker") == "none",
            "before marker=" + v["clear-to-blank"].D("was", "marker") + " after href=" + v["clear-to-blank"].D("s", "href") + " marker=" + v["clear-to-blank"].D("s", "marker"));

        // ---- counter-proofs: still refused ----
        check("FB8 [foreign] a frame to an origin nobody allowed is still refused and named in a warning; the frame stays on its empty document",
            v["foreign"].Warnings.Any(w => w.StartsWith("blocked navigation to https://not-allowed.invalid")) && v["foreign"].D("s", "href") == "about:blank",
            "warnings=" + v["foreign"].WarningText + " href=" + v["foreign"].D("s", "href"));
        check("FB9 [data] a frame to a data: URI is still refused and named in a warning",
            v["data"].Warnings.Any(w => w.StartsWith("blocked navigation to a data: address")) && v["data"].D("s", "href") == "about:blank",
            "warnings=" + v["data"].WarningText + " href=" + v["data"].D("s", "href"));
        // ---- the top level keeps the old rule ----
        Func<FbRun, int> beats = r => int.TryParse(r.D("beats"), out int n) ? n : -1;
        check("FB10 [top-blank] the TOP level of a virtual-host page going to about:blank is still refused, with the warning; the page stays and its script keeps running past the attempt (at 1.5 s; done at 3.5 s with 12 or more heartbeats)",
            v["top-blank"].BlockedBlank == 1 && v["top-blank"].D("top") == FbP + "/top-blank.html" && beats(v["top-blank"]) >= 12,
            "warnings=" + v["top-blank"].WarningText + " top=" + v["top-blank"].D("top") + " beats=" + beats(v["top-blank"]));
        check("FB10b [top-srcdoc] the TOP level going to about:srcdoc is still refused by the library, with the warning: the frame-only allowance does not reach the top level",
            v["top-srcdoc"].Warnings.Contains("blocked navigation to about:srcdoc."),
            "warnings=" + v["top-srcdoc"].WarningText);
        check("FB10c [top-foreign] control: the top level going to an origin nobody allowed is refused with the warning naming it; the page stays and keeps running",
            v["top-foreign"].Warnings.Any(w => w.StartsWith("blocked navigation to https://not-allowed.invalid")) && v["top-foreign"].D("top") == FbP + "/top-foreign.html"
            && beats(v["top-foreign"]) >= 12,
            "warnings=" + v["top-foreign"].WarningText + " top=" + v["top-foreign"].D("top") + " beats=" + beats(v["top-foreign"]));
        foreach (string id in new[] { "top-blank", "top-srcdoc", "top-foreign" })
        {
            var hb = v[id].Of("beat");
            measured("FB10d [" + id + "] after the refused top-level navigation (not this mode's subject; page-refused, rows 300-312, judges it)",
                "heartbeats " + hb.Count + (hb.Count > 0 ? ", the last at " + str(hb.Last(), "ms") + " ms" : "") + " (the attempt was at 1500 ms); done "
                + (v[id].Has("done") ? "arrived" : "never arrived") + "; ExecuteScript('location.href') before " + v[id].Before + ", after " + v[id].Where
                + "; the library also logged: " + fmt(v[id].Warnings.Where(w => !w.StartsWith("blocked navigation"))));
        }

        // ---- the LoadHtml reference: unchanged ----
        check("FB11 [LoadHtml parent] the same frames under an opaque parent: the frame loads, the filled frames keep their content, the cleared frame is emptied, and nothing is logged",
            l["src-later-same"].FrameMsg("hello", "origin") == FbP
            && l["nosrc-dom"].D("s", "text") == "filled" && l["nosrc-dom"].D("s", "origin") == "null"
            && l["nosrc-write"].D("s", "marker") == "write" && l["nosrc-write"].D("s", "text").StartsWith("written")
            && l["created-onload"].D("syncLoad") == "1" && l["created-onload"].D("s", "text") == "onload-filled"
            && l["clear-to-blank"].D("s", "href") == "about:blank"
            && l.Values.Where(r => r.Id != "L:srcdoc").All(r => r.Warnings.Count == 0),
            string.Join("; ", l.Values.Select(r => r.Id + " text=" + r.D("s", "text") + " href=" + r.D("s", "href") + " warnings=" + r.WarningText)));
        check("FB12 [LoadHtml parent, srcdoc] a srcdoc frame under an opaque parent shows its content as about:srcdoc, and nothing is logged",
            l["srcdoc"].FrameMsg("inner", "href") == "about:srcdoc" && l["srcdoc"].Warnings.Count == 0,
            "inner href=" + l["srcdoc"].FrameMsg("inner", "href") + " warnings=" + l["srcdoc"].WarningText);

        try { Directory.Delete(folder, true); } catch { }
        try { Directory.Delete(otherFolder, true); } catch { }
        finish();
    }
}
