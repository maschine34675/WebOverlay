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
//   H:  a page of a local HTTP server (http://127.0.0.1:47331), for redirects:
//       /redirect answers 302 to the foreign URL at once, /slow-redirect a
//       second later, so the mod can send, run a script and answer the
//       page's question while the redirect is still pending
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
        public string LoadedInWindow = "<not asked>";
        public volatile string ExecWindow = "<not asked>";
        public string ExecWindowAtRefusal = "<not asked>";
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
        public bool PongAfter => Of("pong").Any(m => !Again(m) && str(m, "p") == "after");
        public bool PongWindowFirst => Of("pong").Any(m => !Again(m) && str(m, "p") == "window");
        public bool PongWindowAgain => Of("pong").Any(m => Again(m) && str(m, "p") == "window");
        public string Answer => Has("ans") ? str(Of("ans").First(), "v") : "<no answer>";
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
            + " | second page cfg=" + Page2Cfg + " | first page cfg=" + CfgFirst
            + (LoadedInWindow == "<not asked>" ? "" : " | while the redirect was pending: IsPageLoaded=" + LoadedInWindow
                + " script=" + ExecWindowAtRefusal + " (in the end " + ExecWindow + ") pong 'window' first page=" + PongWindowFirst
                + " reloaded page=" + PongWindowAgain + " | the page's question answered=" + Answer);
    }

    private const int PrPort = 47331;
    private static readonly string PrH = "http://127.0.0.1:" + PrPort;
    private const string PrForeign = "https://not-allowed.invalid/x.html";

    /// <summary>
    /// The first page: a heartbeat, an echo for the mod's ping, the retained
    /// channel, and - unless it is the control - the navigation at 1.5 s.
    /// window.name survives the page's own reload and says which run it is.
    /// </summary>
    private static string prScript(string target, bool reload, bool ask = false) =>
        "var beats = 0, again = window.name === 'pr-again';"
        + " setInterval(function () { beats++; out({ t: 'beat', n: beats, again: again }); }, 200);"
        + " overlay.on('cfg', function (p) { out({ t: 'cfg', p: p, again: again }); });"
        + " overlay.on('ping', function (p) { out({ t: 'pong', p: p, again: again }); });"
        + " out({ t: 'up', again: again, href: location.href });"
        + " if (!again) {"
        // Asked just before the page's own navigation; the mod answers half
        // a second later, while the slow redirect is still pending. The
        // deadline falls before the reload, so no answer reads as <null>.
        + (ask ? " setTimeout(function () { overlay.request('ask', 'q', 2800).then(function (v) {"
            + " out({ t: 'ans', v: v === null ? '<null>' : String(v) }); }); }, 1400);" : "")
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
        "H:ctl", "H:redirect", "H:slow", "H:mod-redirect",
        "F:early", "F:late",
    };

    // Set when the slow redirect's request arrives: the navigation has
    // started, and the redirect stays pending for a second from here.
    private static volatile bool PrSlowHit;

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
                // Each on its own: the slow redirect must not hold up the rest.
                ThreadPool.QueueUserWorkItem(_ => prAnswer(ctx, pages));
            }
        }) { IsBackground = true }.Start();
        return listener;
    }

    private static void prAnswer(HttpListenerContext ctx, Dictionary<string, string> pages)
    {
        try
        {
            string path = ctx.Request.Url.AbsolutePath;
            if (path == "/redirect" || path == "/slow-redirect")
            {
                if (path == "/slow-redirect")
                {
                    PrSlowHit = true;
                    Thread.Sleep(1000);
                }
                ctx.Response.StatusCode = 302;
                ctx.Response.RedirectLocation = PrForeign;
                ctx.Response.Close();
                return;
            }
            string html;
            lock (pages) pages.TryGetValue(path, out html);
            if (html == null)
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                return;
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
        // The page's question, answered half a second after it arrives.
        run.Overlay.OnRequest("ask", (payload, reply) =>
            new Thread(() => { Thread.Sleep(500); reply("answer-" + payload); }) { IsBackground = true }.Start());
        PrSlowHit = false;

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
                : name == "slow" ? "'/slow-redirect'"
                : null;
            bool reload = name != "mod-redirect";
            prShow(run, kind, name, fbPage("", prScript(target, reload, name == "slow")), folder, served);
            wait(() => run.Has("up") || run.Failed, 20000);
            if (name == "slow")
            {
                // While the redirect is pending: what the overlay says, and a
                // script and a send from the mod.
                wait(() => PrSlowHit || run.Failed, 4000);
                Thread.Sleep(300);
                run.LoadedInWindow = run.Overlay.IsPageLoaded.ToString();
                run.ExecWindow = "<pending>";
                run.Overlay.ExecuteScript("location.href", res => run.ExecWindow = res ?? "<null>");
                run.Overlay.Post("ping", "window");
            }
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
            run.ExecWindowAtRefusal = run.ExecWindow;
            run.ExecAfter = prExec(run.Overlay, "location.href", 1200);
            run.Overlay.Post("ping", "after");
            wait(() => run.PongAfter, 1200);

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

        // ---- the page's own navigation, allowed, refused at its redirect ----
        foreach (string id in new[] { "H:redirect", "H:slow" })
        {
            PrRun p = r[id];
            string own = PrH + "/" + id.Substring(2) + ".html";
            check("PR10 [" + id + "] the redirect to " + PrForeign + " is refused, once, with the warning naming it, and nothing else is logged - no \"did not load\" about the page that stayed",
                p.CfgFirst && p.Warnings.Count(w => w.StartsWith("blocked navigation to " + PrForeign)) == 1 && p.Other(PrForeign).Count == 0,
                "warnings=" + p.WarningText);
            check("PR11 [" + id + "] afterwards the page that stayed is the loaded target: IsPageLoaded true, ExecuteScript runs on it and answers its URL, a Post reaches it, its heartbeats keep reaching the mod",
                p.LoadedAfter && p.ExecAfter == "\"" + own + "\"" && p.PongAfter && p.BeatsAfter >= 8,
                "IsPageLoaded=" + p.LoadedAfter + " exec=" + p.ExecAfter + " pong=" + p.PongAfter + " heartbeats from 1.8 s to the reload=" + p.BeatsAfter);
            check("PR12 [" + id + "] its own reload is a reload of the target - PageLoaded fires again (twice in all, none for the refusal), the retained value is replayed, a script runs - and the mod's next page does not hear that value",
                p.PageLoadsAfterReload == 2 && p.ReloadSeen && p.CfgAgain && p.Reloaded.StartsWith("\"number")
                && p.ExecAgain == "\"" + own + "\"" && p.Page2Cfg == "none",
                "PageLoaded x" + p.PageLoadsAfterReload + " reload seen=" + p.ReloadSeen + " cfg replayed=" + p.CfgAgain
                + " document=" + p.Reloaded + " exec=" + p.ExecAgain + " second page cfg=" + p.Page2Cfg);
        }
        PrRun slow = r["H:slow"];
        check("PR13 [H:slow] a script and a Post the mod sends while the redirect is pending reach the page that stayed as soon as the redirect is refused - not its reload",
            slow.ExecWindowAtRefusal == "\"" + PrH + "/slow.html\"" && slow.PongWindowFirst && !slow.PongWindowAgain,
            "script answered by the refusal=" + slow.ExecWindowAtRefusal + " (in the end " + slow.ExecWindow + "), pong 'window' in the page that stayed="
            + slow.PongWindowFirst + ", in its reload=" + slow.PongWindowAgain);
        check("PR14 [H:slow] the page's question, asked just before its navigation and answered by the mod while the redirect is pending, gets its answer",
            slow.Answer == "answer-q", "answer=" + slow.Answer);
        measured("PR15 [H:slow] IsPageLoaded while the redirect is pending", "IsPageLoaded=" + slow.LoadedInWindow);

        // ---- the mod's own navigation refused at its redirect: a page that did not load ----
        measured("PR8 [H:mod-redirect] the mod's own Navigate to a URL that redirects to an origin nobody allowed",
            r["H:mod-redirect"].Facts);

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
        foreach (string id in new[] { "F:early", "F:late" })
            check("PR16 [" + id + "] the refused first page is reported once, by the refusal: its cancelled navigation is not reported again as a page that did not load",
                r[id].Other("file:").Count == 0, "other warnings=" + fmt(r[id].Other("file:")));

        // ---- and the mod's own navigation refused at its redirect still says it did not load ----
        PrRun modRedirect = r["H:mod-redirect"];
        check("PR17 [H:mod-redirect] the mod's own Navigate refused at its redirect is still a page that did not load: besides the refusal, one warning naming the URL the mod asked for, and IsPageLoaded false",
            modRedirect.Warnings.Count == 2
            && modRedirect.Warnings.Count(w => w.StartsWith("blocked navigation to " + PrForeign)) == 1
            && modRedirect.Warnings.Count(w => w.StartsWith("the page did not load (" + PrH + "/redirect)")) == 1
            && !modRedirect.LoadedAfter,
            "warnings=" + modRedirect.WarningText + " IsPageLoaded=" + modRedirect.LoadedAfter);

        listener.Stop();
        try { Directory.Delete(folder, true); } catch { }
        finish();
    }
}
