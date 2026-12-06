using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using WebOverlay;

// page-replaced: the PAGE sends itself to a top-level about:srcdoc. The
// filter refuses it like any other URL it does not allow, but for this one
// URL the refusal does not hold: the browser commits its own error page in
// the page's place (row 297). The overlay must then say what is true - the
// mod's page is not loaded - and keep the target, so the mod's next Navigate
// or LoadHtml is the reload or retarget it would be after any failed load.
// Rows 321-326 of docs/FAULT-TESTS.md.
//
// Scenarios, each in an overlay of its own, all with a value posted with
// PostOptions.Retain before the first page is named; V, L and H are the page
// kinds of page-refused (Round19.cs). While the error page shows, the mod
// runs a script, posts a ping and posts a Retain value that tells the page
// not to leave again; then it shows its page again - the same URL, or the
// same markup for LoadHtml:
//   V:srcdoc   location.href = 'about:srcdoc'
//   L:srcdoc   the same on a LoadHtml page
//   H:srcdoc   the same on a page of the HTTP server
//   V:replace  location.replace('about:srcdoc')
//   V:hash     location.href = 'about:srcdoc#x'
//   V:next     as V:srcdoc, but the mod then names a different page
//
// The counterproofs for the other side - a refusal that holds is not a
// replaced page - are page-refused's rows (PR1-PR7, PR16).
//
// Labels: RP1.. are checks; MEASUREMENT lines are behaviour this mode records
// without the library promising it.
internal static partial class NewApi
{
    private static readonly (string id, string how)[] RpScenarios =
    {
        ("V:srcdoc", "location.href = 'about:srcdoc'"),
        ("L:srcdoc", "location.href = 'about:srcdoc'"),
        ("H:srcdoc", "location.href = 'about:srcdoc'"),
        ("V:replace", "location.replace('about:srcdoc')"),
        ("V:hash", "location.href = 'about:srcdoc#x'"),
        ("V:next", "location.href = 'about:srcdoc'"),
    };

    private sealed class RpFacts
    {
        public PrRun Run;
        public string Uri;
        public bool LoadedAfter;
        public int BeatsAfterAttempt;
        public string ExecEarly = "<not asked>";
        public volatile string Exec = "<not asked>";
        public bool ShownAgain, CfgReplayed, PongInPage, Page2Seen;
        public string Page2Cfg = "<no second page>", Page2Ping = "<no second page>";
        public int PageLoadsAtEnd = -1;
        public bool LoadedAtEnd;

        public List<string> Other => Run.Warnings.Where(w => !w.StartsWith("blocked navigation to " + Uri + ".")
            && !w.StartsWith("the browser replaced the page with its error page for " + Uri + " ")).ToList();

        public string Text =>
            "warnings=" + Run.WarningText + " | after: IsPageLoaded=" + LoadedAfter + " first-page heartbeats after the attempt=" + BeatsAfterAttempt
            + " | script sent then: after 0.5 s " + ExecEarly + ", in the end " + Exec
            + (Page2Seen || Run.Id == "V:next"
                ? " | second page: cfg=" + Page2Cfg + " ping=" + Page2Ping
                : " | shown again: seen=" + ShownAgain + " cfg replayed=" + CfgReplayed + " ping 'window' in it=" + PongInPage)
            + " | at the end: PageLoaded x" + PageLoadsAtEnd + " IsPageLoaded=" + LoadedAtEnd;
    }

    /// <summary>
    /// The first page: a heartbeat, an echo for the mod's ping, the retained
    /// channel, and the navigation at 1.5 s - unless the mod has said 'stay',
    /// which it does before it shows the page again.
    /// </summary>
    private static string rpScript(string how) =>
        "var beats = 0, stay = false;"
        + " setInterval(function () { beats++; out({ t: 'beat', n: beats }); }, 200);"
        + " overlay.on('cfg', function (p) { out({ t: 'cfg', p: p }); });"
        + " overlay.on('ping', function (p) { out({ t: 'pong', p: p }); });"
        + " overlay.on('stay', function () { stay = true; });"
        + " out({ t: 'up', href: location.href });"
        + " setTimeout(function () { if (!stay) { " + how + "; } }, 1500);";

    private static readonly string RpPage2 = fbPage("",
        "var got = 'none', pinged = 'none';"
        + " overlay.on('cfg', function (p) { got = p; }); overlay.on('ping', function (p) { pinged = p; });"
        + " setTimeout(function () { out({ t: 'p2', cfg: got, ping: pinged, href: location.href }); }, 800);");

    private static RpFacts rpRun(string id, string how, string folder, Dictionary<string, string> served)
    {
        char kind = id[0];
        string name = id.Substring(2);
        var run = new PrRun { Id = id };
        var f = new RpFacts { Run = run, Uri = how.Contains("#x") ? "about:srcdoc#x" : "about:srcdoc" };
        Program.ClearLog();
        run.Overlay = WebOverlays.Create("PageReplaced-" + kind + "-" + name, new OverlayOptions
        {
            Width = 360,
            Height = 240,
            RememberBounds = false,
            VirtualHosts = new[] { new VirtualHost("probe.assets", folder) },
        });
        if (run.Overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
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

        string page = fbPage("", rpScript(how));
        prShow(run, kind, name, page, folder, served);
        wait(() => run.Has("up") || run.Failed, 20000);
        wait(() => Program.WarningContains("blocked navigation") || run.Failed, 4000);
        // Long enough for a page that stayed to beat seven times more.
        Thread.Sleep(1500);
        f.LoadedAfter = run.Overlay.IsPageLoaded;
        f.BeatsAfterAttempt = run.Of("beat").Count(m => PrRun.Ms(m) >= 1700);

        // While the error page shows: a script, a send, and the word that
        // keeps the page from leaving again once it is back.
        f.Exec = "<pending>";
        run.Overlay.ExecuteScript("location.href", r => f.Exec = r ?? "<null>");
        run.Overlay.Post("ping", "window");
        run.Overlay.Post("stay", "1", PostOptions.Retain);
        Thread.Sleep(500);
        f.ExecEarly = f.Exec;

        int upBefore = run.Of("up").Count, cfgBefore = run.Of("cfg").Count;
        if (name == "next")
        {
            prShow(run, kind, "page2", RpPage2, folder, served);
            wait(() => run.Has("p2") || run.Failed, 10000);
            f.Page2Seen = run.Has("p2");
            if (f.Page2Seen)
            {
                f.Page2Cfg = str(run.Of("p2").First(), "cfg");
                f.Page2Ping = str(run.Of("p2").First(), "ping");
            }
        }
        else
        {
            // The same page again: a reload of the target.
            prShow(run, kind, name, page, folder, served);
            wait(() => run.Of("up").Count > upBefore || run.Failed, 10000);
            wait(() => run.Of("pong").Any(m => str(m, "p") == "window"), 2000);
            f.ShownAgain = run.Of("up").Count > upBefore;
            f.CfgReplayed = run.Of("cfg").Count > cfgBefore;
            f.PongInPage = run.Of("pong").Any(m => str(m, "p") == "window");
        }
        Thread.Sleep(300);
        f.PageLoadsAtEnd = run.PageLoads;
        f.LoadedAtEnd = run.Overlay.IsPageLoaded;
        run.Warnings = Program.AllWarnings();
        Console.WriteLine("SCENARIO " + id + " (" + how + "): " + f.Text);
        run.Overlay.Dispose();
        Thread.Sleep(400);
        return f;
    }

    internal static void PageReplaced(string only = null)
    {
        string folder = Path.Combine(Path.GetTempPath(), "page-replaced-probe");
        Directory.CreateDirectory(folder);
        var served = new Dictionary<string, string>();
        using HttpListener listener = prServe(served);
        Program.ClearLog();

        if (only != null)
        {
            // A subset for looking, not a row: printed, nothing judged.
            foreach (var (id, how) in RpScenarios.Where(s => s.id.StartsWith(only)))
                rpRun(id, how, folder, served);
            Environment.Exit(0);
        }
        var r = RpScenarios.ToDictionary(s => s.id, s => rpRun(s.id, s.how, folder, served));

        foreach (var (id, how) in RpScenarios)
        {
            RpFacts f = r[id];
            check("RP1 [" + id + "] " + how + " is refused, once, and then reported once as a page the browser replaced with its error page for " + f.Uri + "; nothing else is logged",
                f.Run.Warnings.Count(w => w.StartsWith("blocked navigation to " + f.Uri + ".")) == 1
                && f.Run.Warnings.Count(w => w.StartsWith("the browser replaced the page with its error page for " + f.Uri + " ")) == 1
                && f.Other.Count == 0,
                "warnings=" + f.Run.WarningText);
            check("RP2 [" + id + "] afterwards the overlay is not loaded: IsPageLoaded false",
                !f.LoadedAfter, "IsPageLoaded=" + f.LoadedAfter);
        }

        foreach (var (id, _) in RpScenarios.Where(s => s.id != "V:next"))
        {
            RpFacts f = r[id];
            string own = id[0] == 'L' ? "about:blank"
                : id[0] == 'H' ? PrH + "/" + id.Substring(2) + ".html"
                : FbP + "/" + id.Substring(2) + ".html";
            check("RP3 [" + id + "] when the mod shows its page again it loads - PageLoaded fires (twice in all) and IsPageLoaded is true - and the script and the Post the mod sent while the error page showed reach it: the script answers its URL",
                f.ShownAgain && f.PageLoadsAtEnd == 2 && f.LoadedAtEnd && f.PongInPage && f.Exec == "\"" + own + "\"",
                "shown again=" + f.ShownAgain + " PageLoaded x" + f.PageLoadsAtEnd + " IsPageLoaded=" + f.LoadedAtEnd
                + " ping 'window' in it=" + f.PongInPage + " script=" + f.Exec);
            check("RP4 [" + id + "] showing it again is a reload of the target, not a new one: the retained value is replayed to it",
                f.CfgReplayed, "cfg replayed=" + f.CfgReplayed);
        }

        RpFacts next = r["V:next"];
        check("RP5 [V:next] a different page named after the replacement is a retarget: it loads, and hears neither the retained value nor the ping sent while the error page showed; the script sent then is answered with null, not run on it",
            next.Page2Seen && next.Page2Cfg == "none" && next.Page2Ping == "none" && next.Exec == "<null>"
            && next.PageLoadsAtEnd == 2 && next.LoadedAtEnd,
            "second page seen=" + next.Page2Seen + " cfg=" + next.Page2Cfg + " ping=" + next.Page2Ping + " script=" + next.Exec
            + " PageLoaded x" + next.PageLoadsAtEnd + " IsPageLoaded=" + next.LoadedAtEnd);

        measured("RP6 [all] the first page's heartbeats after its navigation at 1.5 s (it is gone), and what the script sent while the error page showed had after half a second",
            string.Join("; ", RpScenarios.Select(s => s.id + ": beats=" + r[s.id].BeatsAfterAttempt + " script=" + r[s.id].ExecEarly)));

        listener.Stop();
        try { Directory.Delete(folder, true); } catch { }
        finish();
    }
}
