using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using WebOverlay;

// page-refused: the PAGE starts a top-level navigation of its own - a link,
// location.href - and the origin filter refuses it. The page stays on screen
// and keeps running, so it is still the mod's page: a script and a send from
// the mod, the page's own messages, its own reload and the mod's next
// retarget must all treat it as the target. Rows 300 onward of
// docs/FAULT-TESTS.md.
//
// Scenarios, each in an overlay of its own, all with a value posted with
// PostOptions.Retain before the first page is named:
//   V:  a page of a virtual host (https://probe.assets), shown with Navigate
//   L:  a LoadHtml page
//   H:  a page of a local HTTP server (http://127.0.0.1:47331), for redirects
//   ctl the same page without any navigation attempt: the control
//   F:  counterproofs - the mod's OWN first page refused, which must still be
//       forgotten so the state set up before it reaches the page named next
//
// Labels: PR1.. are checks; MEASUREMENT lines are behaviour this mode records
// without the library promising it.
internal static partial class NewApi
{
    private sealed class PrRun
    {
        public string Id;
        public IWebOverlay Overlay;
        public int PageLoads;
        public volatile bool Failed;
        private readonly List<JsonElement> messages = new List<JsonElement>();
        public List<string> Warnings = new List<string>();
        public bool LoadedAfter;
        public string ExecAfter = "<not asked>", ExecAgain = "<not asked>", Reloaded = "<not asked>";
        public int PageLoadsAfterReload = -1;

        public void Add(JsonElement e) { lock (messages) messages.Add(e); }

        public List<JsonElement> Of(string type)
        {
            lock (messages) return messages.Where(m => str(m, "t") == type).ToList();
        }

        public bool Has(string type) => Of(type).Count > 0;

        public static bool Again(JsonElement m) =>
            m.TryGetProperty("again", out JsonElement a) && a.ValueKind == JsonValueKind.True;

        public static double Ms(JsonElement m) =>
            m.TryGetProperty("ms", out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : -1;

        public bool CfgFirst => Of("cfg").Any(m => !Again(m));
        public bool CfgAgain => Of("cfg").Any(Again);
        public bool PongFirst => Of("pong").Any(m => !Again(m));
        public bool PongAgain => Of("pong").Any(Again);
        public bool ReloadSeen => Of("up").Any(Again);
        public int BeatsAfter => Of("beat").Count(m => !Again(m) && Ms(m) >= 1800);
        public string Page2Cfg => Has("p2") ? str(Of("p2").First(), "cfg") : "<no second page>";

        public List<string> Other(string blocked) =>
            Warnings.Where(w => blocked == null || !w.StartsWith("blocked navigation to " + blocked)).ToList();

        public string WarningText => Warnings.Count == 0 ? "(none)" : string.Join(" ; ", Warnings);

        public string LastFirstBeat
        {
            get
            {
                var first = Of("beat").Where(m => !Again(m)).ToList();
                return first.Count == 0 ? "-" : Ms(first.Last()).ToString("0");
            }
        }

        public string Facts =>
            "warnings=" + WarningText + " | after: IsPageLoaded=" + LoadedAfter + " exec=" + ExecAfter
            + " pong=" + PongFirst + " beats>=1.8s=" + BeatsAfter + " (last first-page beat at " + LastFirstBeat + " ms)"
            + " | reload: seen=" + ReloadSeen + " PageLoaded x" + PageLoadsAfterReload + " cfg replayed=" + CfgAgain + " exec=" + ExecAgain
            + " document=" + Reloaded + " pong into it=" + PongAgain
            + " | second page cfg=" + Page2Cfg + " | first page cfg=" + CfgFirst;
    }

    private const int PrPort = 47331;
    private static readonly string PrH = "http://127.0.0.1:" + PrPort;
    private const string PrForeign = "https://not-allowed.invalid/x.html";

    /// <summary>
    /// The first page: a heartbeat, an echo for the mod's ping, the retained
    /// channel, and - unless it is the control - the navigation at 1.5 s.
    /// window.name survives the page's own reload and says which run it is.
    /// </summary>
    private static string prScript(string target, bool reload) =>
        "var beats = 0, again = window.name === 'pr-again';"
        + " setInterval(function () { beats++; out({ t: 'beat', n: beats, again: again }); }, 200);"
        + " overlay.on('cfg', function (p) { out({ t: 'cfg', p: p, again: again }); });"
        + " overlay.on('ping', function (p) { out({ t: 'pong', p: p, again: again }); });"
        + " out({ t: 'up', again: again, href: location.href });"
        + " if (!again) {"
        + (target == null ? "" : " setTimeout(function () { location.href = " + target + "; }, 1500);")
        + (reload ? " setTimeout(function () { window.name = 'pr-again'; location.reload(); }, 4500);" : "")
        + " }";

    private static readonly string PrPage2 = fbPage("",
        "var got = 'none'; overlay.on('cfg', function (p) { got = p; });"
        + " setTimeout(function () { out({ t: 'p2', cfg: got, href: location.href }); }, 800);");

    private static readonly string[] PrScenarios =
    {
        "V:ctl", "V:foreign", "V:blank",
        "L:ctl", "L:foreign",
        "H:ctl", "H:redirect", "H:mod-redirect",
        "F:early", "F:late",
    };

    private static HttpListener prServe(Dictionary<string, string> pages)
    {
        var listener = new HttpListener();
        listener.Prefixes.Add(PrH + "/");
        listener.Start();
        new Thread(() =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = listener.GetContext(); } catch { break; }
                try
                {
                    string path = ctx.Request.Url.AbsolutePath;
                    if (path == "/redirect")
                    {
                        ctx.Response.StatusCode = 302;
                        ctx.Response.RedirectLocation = PrForeign;
                        ctx.Response.Close();
                        continue;
                    }
                    string html;
                    lock (pages) pages.TryGetValue(path, out html);
                    if (html == null)
                    {
                        ctx.Response.StatusCode = 404;
                        ctx.Response.Close();
                        continue;
                    }
                    byte[] body = Encoding.UTF8.GetBytes(html);
                    ctx.Response.ContentType = "text/html; charset=utf-8";
                    ctx.Response.Headers["Cache-Control"] = "no-store";
                    ctx.Response.OutputStream.Write(body, 0, body.Length);
                    ctx.Response.Close();
                }
                catch
                {
                }
            }
        }) { IsBackground = true }.Start();
        return listener;
    }

    private static string prExec(IWebOverlay overlay, string script, int timeoutMs)
    {
        string result = null;
        bool answered = false;
        overlay.ExecuteScript(script, r => { result = r; answered = true; });
        wait(() => answered, timeoutMs);
        return answered ? (result ?? "<null>") : "<no answer>";
    }

    private static void prShow(PrRun run, char kind, string name, string html, string folder, Dictionary<string, string> served)
    {
        if (kind == 'L')
        {
            run.Overlay.LoadHtml(html);
        }
        else if (kind == 'H')
        {
            lock (served) served["/" + name + ".html"] = html;
            run.Overlay.Navigate(PrH + "/" + name + ".html");
        }
        else
        {
            File.WriteAllText(Path.Combine(folder, name + ".html"), html);
            run.Overlay.Navigate(FbP + "/" + name + ".html");
        }
    }

    private static PrRun prRun(string id, string folder, Dictionary<string, string> served)
    {
        char kind = id[0];
        string name = id.Substring(2);
        var run = new PrRun { Id = id };
        Program.ClearLog();
        bool ready = false;
        run.Overlay = WebOverlays.Create("PageRefused-" + kind + "-" + name, new OverlayOptions
        {
            Width = 360,
            Height = 240,
            RememberBounds = false,
            VirtualHosts = new[] { new VirtualHost("probe.assets", folder) },
        });
        if (run.Overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        run.Overlay.Ready += () => ready = true;
        run.Overlay.PageLoaded += () => Interlocked.Increment(ref run.PageLoads);
        run.Overlay.Failed += () => run.Failed = true;
        run.Overlay.ChannelMessage += (channel, payload) =>
        {
            if (channel != "fb") return;
            try { run.Add(JsonDocument.Parse(payload).RootElement.Clone()); }
            catch { }
        };
        // Set up before any page is named: it belongs to the first page.
        run.Overlay.Post("cfg", "one", PostOptions.Retain);

        if (kind == 'F')
        {
            // The mod's own first page, refused by the filter: a file: URI
            // has no origin to trust. "early" names it before the browser
            // exists, so the library replays it on its internal path; "late"
            // names it after Ready, through Navigate itself.
            if (name == "late")
                wait(() => ready || run.Failed, 20000);
            run.Overlay.Navigate("file:///C:/nothing-here.html");
            wait(() => Program.WarningContains("blocked navigation") || run.Failed, 20000);
            Thread.Sleep(500);
        }
        else
        {
            string target = name == "foreign" ? "'" + PrForeign + "'"
                : name == "blank" ? "'about:blank'"
                : name == "redirect" ? "'/redirect'"
                : null;
            bool reload = name != "mod-redirect";
            prShow(run, kind, name, fbPage("", prScript(target, reload)), folder, served);
            wait(() => run.Has("up") || run.Failed, 20000);
            if (name == "mod-redirect")
            {
                // The mod's own navigation, allowed, whose redirect is refused.
                Thread.Sleep(500);
                run.Overlay.Navigate(PrH + "/redirect");
            }
            if (target != null || name == "mod-redirect")
                wait(() => Program.WarningContains("blocked navigation"), 4000);
            else
                Thread.Sleep(1800);
            Thread.Sleep(name == "mod-redirect" ? 1500 : 300);

            run.LoadedAfter = run.Overlay.IsPageLoaded;
            run.ExecAfter = prExec(run.Overlay, "location.href", 1200);
            run.Overlay.Post("ping", "after");
            wait(() => run.PongFirst, 1200);

            if (reload)
            {
                wait(() => run.ReloadSeen || run.Failed, 6000);
                Thread.Sleep(800);
                run.PageLoadsAfterReload = run.PageLoads;
                run.ExecAgain = prExec(run.Overlay, "location.href", 1200);
                // What the reloaded document is: the page's own script running
                // in it (typeof beats), and how many elements its body has.
                run.Reloaded = prExec(run.Overlay, "typeof beats + ',' + (document.body ? document.body.children.length : -1)", 1200);
            }
        }

        // The mod names the next page.
        prShow(run, kind == 'F' ? 'V' : kind, "page2", PrPage2, folder, served);
        wait(() => run.Has("p2") || run.Failed, 10000);
        Thread.Sleep(300);
        run.Warnings = Program.AllWarnings();
        Console.WriteLine("SCENARIO " + run.Id + ": " + run.Facts + " | PageLoaded x" + run.PageLoads);
        run.Overlay.Dispose();
        Thread.Sleep(400);
        return run;
    }

    internal static void PageRefused(string only = null)
    {
        string folder = Path.Combine(Path.GetTempPath(), "page-refused-probe");
        Directory.CreateDirectory(folder);
        var served = new Dictionary<string, string>();
        using HttpListener listener = prServe(served);
        Program.ClearLog();

        if (only != null)
        {
            // A subset for looking, not a row: printed, nothing judged.
            foreach (string id in PrScenarios.Where(s => s.StartsWith(only)))
                prRun(id, folder, served);
            Environment.Exit(0);
        }
        var r = PrScenarios.ToDictionary(id => id, id => prRun(id, folder, served));

        // ---- the controls: the harness itself works on every kind of page ----
        foreach (string id in new[] { "V:ctl", "L:ctl", "H:ctl" })
        {
            PrRun c = r[id];
            bool inline = id[0] == 'L';
            check("PR0 [" + id + "] control without a navigation attempt: nothing logged; a script and a send reach the page; its own reload fires PageLoaded again"
                    + (inline ? "" : " and gets the retained value") + "; the next page does not",
                c.Warnings.Count == 0 && c.CfgFirst && c.LoadedAfter && c.ExecAfter.StartsWith("\"") && c.PongFirst && c.BeatsAfter >= 8
                && c.PageLoadsAfterReload == 2 && c.ExecAgain.StartsWith("\"") && c.Page2Cfg == "none"
                && (inline || (c.ReloadSeen && c.CfgAgain && c.Reloaded.StartsWith("\"number"))),
                c.Facts);
        }
        measured("PR0b [L:ctl] what a LoadHtml page's own location.reload() brings back",
            "reload seen by the page's script=" + r["L:ctl"].ReloadSeen + ", the document (typeof beats, body children)=" + r["L:ctl"].Reloaded
            + ", its URL=" + r["L:ctl"].ExecAgain + ", PageLoaded x" + r["L:ctl"].PageLoadsAfterReload + ", retained value heard=" + r["L:ctl"].CfgAgain);

        // ---- the page's own navigation, refused at its start ----
        foreach (string id in new[] { "V:foreign", "V:blank", "L:foreign" })
        {
            PrRun p = r[id];
            string blocked = id.EndsWith("blank") ? "about:blank" : PrForeign;
            string own = id[0] == 'L' ? "about:blank" : FbP + "/" + id.Substring(2) + ".html";
            check("PR1 [" + id + "] the page's navigation to " + blocked + " is refused, once, with the warning naming it",
                p.Warnings.Count(w => w.StartsWith("blocked navigation to " + blocked)) == 1 && p.CfgFirst,
                "warnings=" + p.WarningText);
            check("PR2 [" + id + "] afterwards the page is still the mod's target: IsPageLoaded stays true and ExecuteScript runs on it and answers its URL",
                p.LoadedAfter && p.ExecAfter == "\"" + own + "\"",
                "IsPageLoaded=" + p.LoadedAfter + " exec=" + p.ExecAfter);
            check("PR3 [" + id + "] a Post afterwards reaches the page",
                p.PongFirst, "pong=" + p.PongFirst);
            check("PR4 [" + id + "] the page's own messages after the attempt still reach the mod",
                p.BeatsAfter >= 8, "heartbeats from 1.8 s to the reload=" + p.BeatsAfter);
            bool inline = id[0] == 'L';
            check("PR5 [" + id + "] the page's own reload afterwards is a reload of the target: PageLoaded fires again"
                    + (inline ? " (the reloaded inline document is empty, as in the control - PR0b)" : ", the retained value is replayed to it, a script runs on it"),
                p.PageLoadsAfterReload == 2 && p.ExecAgain == "\"" + own + "\""
                && (inline ? p.Reloaded == r["L:ctl"].Reloaded : p.ReloadSeen && p.CfgAgain && p.Reloaded.StartsWith("\"number")),
                "reload seen=" + p.ReloadSeen + " PageLoaded x" + p.PageLoadsAfterReload + " cfg replayed=" + p.CfgAgain + " exec=" + p.ExecAgain + " document=" + p.Reloaded);
            check("PR6 [" + id + "] the mod's next page is a retarget: it does not receive the retained value that belonged to the page left",
                p.Page2Cfg == "none", "second page cfg=" + p.Page2Cfg);
            check("PR7 [" + id + "] nothing is logged but the refusal",
                p.Other(blocked).Count == 0, "other warnings=" + fmt(p.Other(blocked)));
        }

        // ---- a redirect refused after the navigation had started ----
        foreach (string id in new[] { "H:redirect", "H:mod-redirect" })
            measured("PR8 [" + id + "] " + (id == "H:redirect"
                    ? "the page goes to a URL of its own server that redirects to an origin nobody allowed"
                    : "the mod's own Navigate to a URL that redirects to an origin nobody allowed"),
                r[id].Facts);

        // ---- counterproofs: the mod's own first page refused is still forgotten ----
        foreach (string id in new[] { "F:early", "F:late" })
        {
            PrRun f = r[id];
            check("PR9 [" + id + "] the mod's own first page refused by the filter (" + (id == "F:early" ? "named before the browser existed, replayed by the library" : "named after Ready") + ") is still forgotten: the state set up before it reaches the page named next",
                f.Warnings.Any(w => w.StartsWith("blocked navigation to file:")) && f.Page2Cfg == "one",
                "warnings=" + f.WarningText + " second page cfg=" + f.Page2Cfg);
        }
        measured("PR9b [F:early, F:late] what else the refused first page logs",
            fmt(r["F:early"].Other("file:").Concat(r["F:late"].Other("file:"))));

        listener.Stop();
        try { Directory.Delete(folder, true); } catch { }
        finish();
    }
}
