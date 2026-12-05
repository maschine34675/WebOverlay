using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using WebOverlay;

// user-scripts: OverlayOptions.UserScripts (1.13.0), scripts of the mod that
// run in every document before the page's own scripts.
//
// No input of any kind. The pages are served through a virtual host (a real
// origin, a same-origin iframe) or handed over with LoadHtml (an opaque
// origin), and each one reports what the scripts left behind in `window.__us`
// through the message bridge. Overlays are made one after another and
// disposed; the only desktop effect is their windows showing for a moment.
internal static partial class NewApi
{
    // The scripts every overlay of this mode registers, in this order. Each
    // one leaves a mark in window.__us, so what ran, where and in which order
    // reads straight off the page.
    private static UserScript[] userScriptSet() => new[]
    {
        new UserScript("(window.__us = window.__us || []).push('A' + (window.overlay ? '+ov' : '-ov'));"
            + " window.__early = 'A';"
            + " \"use strict\";"),
        new UserScript("throw new Error('probe-user-throw');"),
        new UserScript("(window.__us = window.__us || []).push('B'); window.__early += '>B';"),
        new UserScript("(window.__us = window.__us || []).push('T');") { TopFrameOnly = true },
        new UserScript("(window.__us = window.__us || []).push('O');") { Origins = new[] { "https://us.assets" } },
        new UserScript("(window.__us = window.__us || []).push('X');") { Origins = new[] { "https://other.example" } },
        new UserScript("(window.__us = window.__us || []).push('N');") { Origins = new[] { "null" } },
        new UserScript("(window.__us = window.__us || []).push('TO');")
            { TopFrameOnly = true, Origins = new[] { "HTTPS://US.ASSETS/ignored/path" } },
        new UserScript("(window.__us = window.__us || []).push('Z');") { Origins = new[] { "not an origin", "ftp://us.assets" } },
        new UserScript("(window.__us = window.__us || []).push('M');") { Origins = new[] { "ftp://us.assets", "https://us.assets" } },
        // Strict mode and a global lexical binding, unrestricted: handed over untouched.
        new UserScript("\"use strict\"; try { undeclaredByProbe = 1; window.__strictU = 'sloppy'; } catch (e) { window.__strictU = 'strict'; }"
            + " let __letU = 1; // a trailing comment"),
        // The same text with a restriction: wrapped in a block.
        new UserScript("\"use strict\"; try { undeclaredByProbe2 = 1; window.__strictW = 'sloppy'; } catch (e) { window.__strictW = 'strict'; }"
            + " let __letW = 1; // a trailing comment") { TopFrameOnly = true },
    };

    private const string UserScriptReport = @"
<script>
window.__atParse = (window.__us || []).join(',') + '/' + window.__early;
</script>";

    // Exactly MaxUserScriptLength characters, and valid: the padding is a comment.
    private static string bigScript()
    {
        const string head = "(window.__us = window.__us || []).push('big');/*", tail = "*/";
        return head + new string('x', OverlayOptions.MaxUserScriptLength - head.Length - tail.Length) + tail;
    }

    internal static void UserScriptsProbe()
    {
        string folder = Path.Combine(Path.GetTempPath(), "user-scripts-probe");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "frame.html"),
            "<!doctype html><html><head>" + UserScriptReport + "</head><body>frame</body></html>");
        File.WriteAllText(Path.Combine(folder, "index.html"),
            "<!doctype html><html><head>" + UserScriptReport + "</head><body><iframe id='f' src='frame.html'></iframe>"
            + @"<script>
            var parseTime = window.__early;      // read by the page's own inline script, at parse time
            window.addEventListener('load', function () {
              var f = document.getElementById('f').contentWindow;
              var b = document.createElement('iframe'); document.body.appendChild(b);
              var bw = b.contentWindow;
              function j(w) { try { return (w.__us || []).join(','); } catch (e) { return 'ERR' + e.name; } }
              window.chrome.webview.postMessage('doc:' + [
                'parseTime=' + parseTime, 'atParse=' + window.__atParse, 'top=' + j(window), 'frame=' + j(f),
                'frameAtParse=' + f.__atParse, 'blank=' + j(bw), 'blankOrigin=' + bw.origin, 'blankLocOrigin=' + bw.location.origin, 'origin=' + window.origin,
                'strictU=' + window.__strictU, 'strictW=' + window.__strictW,
                'letU=' + typeof __letU, 'letW=' + typeof __letW].join('|'));
            });
            </script></body></html>");

        Program.ClearLog();
        var docs = new ConcurrentQueue<string>();
        Func<ConcurrentQueue<string>, int, Dictionary<string, string>> latest = (q, n) =>
        {
            string[] all = q.ToArray();
            if (all.Length < n) return null;
            return all[n - 1].Split('|').Select(p => p.Split(new[] { '=' }, 2))
                .ToDictionary(p => p[0], p => p.Length > 1 ? p[1] : "");
        };
        Func<Dictionary<string, string>, string, string> get = (d, k) => d != null && d.ContainsKey(k) ? d[k] : "<none>";

        // ---- the mapped page, navigated at once: nothing waits for Ready ----
        bool failed = false;
        var overlay = WebOverlays.Create("UserScriptsProbe", new OverlayOptions
        {
            Width = 500, Height = 400,
            VirtualHosts = new[] { new VirtualHost("us.assets", folder) },
            UserScripts = userScriptSet(),
        });
        if (overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        overlay.Failed += () => failed = true;
            overlay.MessageReceived += m => { if (m.StartsWith("doc:")) docs.Enqueue(m.Substring(4)); };
        overlay.Navigate("https://us.assets/index.html");
        wait(() => docs.Count >= 1 || failed, 25000);
        var d1 = latest(docs, 1);
        Console.WriteLine("first document: " + string.Join(" | ", docs.ToArray()));

        check("U1 the first document, navigated for right after Create, already has the scripts' marks (they were registered before the navigation began)",
            !failed && get(d1, "top").Contains("A"), get(d1, "top"));
        check("U2 a global the script set is read by the page's own first inline script at parse time (before any page script)",
            get(d1, "parseTime") == "A>B" && get(d1, "atParse").EndsWith("/A>B"), get(d1, "parseTime") + " / " + get(d1, "atParse"));
        check("U3 the scripts run in the order given, a script that throws does not stop the next, and window.overlay (the library's shim) already exists for the first",
            get(d1, "top") == "A+ov,B,T,O,TO,M", get(d1, "top"));
        check("U4 TopFrameOnly: the same-origin iframe of the mapped host runs the unrestricted and the origin-matching scripts, not T or TO",
            get(d1, "frame") == "A+ov,B,O,M", get(d1, "frame"));
        check("U5 the iframe saw its marks at ITS parse time too",
            get(d1, "frameAtParse") == "A+ov,B,O,M/A>B", get(d1, "frameAtParse"));
        check("U6 an origin that does not match (X) and one of an unusable form (Z) never run; a list mixing a bad and a good entry runs (M); scheme and host case and a path in an entry do not matter (TO)",
            !get(d1, "top").Contains("X") && !get(d1, "top").Contains("Z") && get(d1, "top").Contains("M") && get(d1, "top").Contains("TO")
            && Program.WarningContains("user script 9 is skipped: none of its origins is valid"),
            get(d1, "top"));
        check("U7 an origin entry 'null' does not match a page with a real origin",
            !get(d1, "top").Contains("N") && !get(d1, "frame").Contains("N"), get(d1, "top"));
        string blank = get(d1, "blank"), blankOrigin = get(d1, "blankOrigin");
        Console.WriteLine("blank iframe: scripts=[" + blank + "] window.origin=" + blankOrigin);
        check("U8 an about:blank iframe the page builds inherits the origin and is judged by it - window.origin is the page's while location.origin reads 'null', which is why window.origin is the one compared: the same scripts as a real frame of that origin",
            blankOrigin == "https://us.assets" && blank == "A+ov,B,O,M" && get(d1, "blankLocOrigin") == "null",
            blank + " / " + blankOrigin + " / location.origin=" + get(d1, "blankLocOrigin"));
        check("U9 an unrestricted script is passed through untouched (its \"use strict\" works, its let is global); a restricted one is wrapped (no strict mode, let local to the block)",
            get(d1, "strictU") == "strict" && get(d1, "letU") == "number" && get(d1, "strictW") == "sloppy" && get(d1, "letW") == "undefined",
            get(d1, "strictU") + "," + get(d1, "letU") + "," + get(d1, "strictW") + "," + get(d1, "letW"));

        // ---- a later document gets them as well -----------------------------
        overlay.Navigate("https://us.assets/index.html?second");
        wait(() => docs.Count >= 2 || failed, 15000);
        var d2 = latest(docs, 2);
        check("U10 a later navigation of the same overlay is covered too: same marks, again from the top",
            get(d2, "top") == "A+ov,B,T,O,TO,M" && get(d2, "parseTime") == "A>B", get(d2, "top") + " / " + get(d2, "parseTime"));
        overlay.Dispose();
        Thread.Sleep(300);

        // ---- LoadHtml: an opaque origin --------------------------------------
        var inlineDocs = new ConcurrentQueue<string>();
        failed = false;
        var inline = WebOverlays.Create("UserScriptsInlineProbe", new OverlayOptions
        {
            Width = 500, Height = 400, UserScripts = userScriptSet(),
        });
        if (inline == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        inline.Failed += () => failed = true;
        inline.MessageReceived += m => { if (m.StartsWith("doc:")) inlineDocs.Enqueue(m.Substring(4)); };
        inline.LoadHtml("<!doctype html><html><head>" + UserScriptReport + "</head><body><script>"
            + "var parseTime = window.__early;"
            + "window.addEventListener('load', function () {"
            + " var b = document.createElement('iframe'); document.body.appendChild(b);"
            + " window.chrome.webview.postMessage('doc:' + ['parseTime=' + parseTime, 'top=' + (window.__us || []).join(','),"
            + " 'origin=' + window.origin, 'locOrigin=' + location.origin, 'blank=' + (b.contentWindow.__us || []).join(','),"
            + " 'blankOrigin=' + b.contentWindow.origin].join('|')); });"
            + "</script></body></html>");
        wait(() => inlineDocs.Count >= 1 || failed, 25000);
        var i1 = latest(inlineDocs, 1);
        Console.WriteLine("LoadHtml document: " + string.Join(" | ", inlineDocs.ToArray()));
        check("U11 a LoadHtml document (the first the overlay has) has the scripts before its own, in order",
            get(i1, "parseTime") == "A>B" && get(i1, "top").StartsWith("A+ov,B"), get(i1, "top") + " / " + get(i1, "parseTime"));
        check("U12 its origin is opaque (window.origin 'null'): only the unrestricted scripts, TopFrameOnly and the entry 'null' (N) run; every real-origin entry (O, TO, M, X, Z) is out",
            get(i1, "origin") == "null" && get(i1, "locOrigin") == "null" && get(i1, "top") == "A+ov,B,T,N", get(i1, "origin") + " / " + get(i1, "top"));
        check("U13 an about:blank frame of an opaque page inherits the opaque origin and gets the unrestricted scripts and N, not T",
            get(i1, "blankOrigin") == "null" && get(i1, "blank") == "A+ov,B,N", get(i1, "blank") + " / " + get(i1, "blankOrigin"));
        inline.Dispose();
        Thread.Sleep(300);

        // ---- the options are copied at Create ---------------------------------
        var copyDocs = new ConcurrentQueue<string>();
        failed = false;
        UserScript[] mine = userScriptSet();
        var copyOptions = new OverlayOptions
        {
            Width = 500, Height = 400,
            VirtualHosts = new[] { new VirtualHost("us.assets", folder) },
            UserScripts = mine,
        };
        var copy = WebOverlays.Create("UserScriptsCopyProbe", copyOptions);
        if (copy == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        copy.Failed += () => failed = true;
        copy.MessageReceived += m => { if (m.StartsWith("doc:")) copyDocs.Enqueue(m.Substring(4)); };
        // Everything a mod can still reach, changed before the first document exists.
        mine[0].Source = "window.__us = ['MUTATED'];";
        mine[2] = null;
        mine[3].TopFrameOnly = false;
        mine[4].Origins[0] = "https://elsewhere.example";
        mine[6].Origins = null;
        copyOptions.UserScripts = new UserScript[0];
        copy.Navigate("https://us.assets/index.html");
        wait(() => copyDocs.Count >= 1 || failed, 25000);
        var c1 = latest(copyDocs, 1);
        check("U14 a mod that edits its list, its entries or their origins after Create changes nothing: the document is the one of U3",
            get(c1, "top") == "A+ov,B,T,O,TO,M" && get(c1, "frame") == "A+ov,B,O,M", get(c1, "top") + " / " + get(c1, "frame"));
        copy.Dispose();
        Thread.Sleep(300);

        // ---- a registration the browser refuses ---------------------------------
        Type host = typeof(WebOverlays).Assembly.GetType("WebOverlay.OverlayHost");
        FieldInfo seam = host.GetField("SimulateUserScriptRejection", BindingFlags.NonPublic | BindingFlags.Static);
        Program.ClearLog();
        seam.SetValue(null, true);
        var rejDocs = new ConcurrentQueue<string>();
        bool rejFailed = false;
        var rej = WebOverlays.Create("UserScriptsRejectedProbe", new OverlayOptions
        {
            Width = 500, Height = 400,
            UserScripts = new[]
            {
                new UserScript("(window.__us = window.__us || []).push('P');"),
                new UserScript("(window.__us = window.__us || []).push('Q');"),
                new UserScript("(window.__us = window.__us || []).push('R');"),
            },
        });
        if (rej == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        rej.Failed += () => rejFailed = true;
        rej.MessageReceived += m => { if (m.StartsWith("doc:")) rejDocs.Enqueue(m.Substring(4)); };
        rej.LoadHtml("<!doctype html><html><body><script>window.chrome.webview.postMessage('doc:top=' + (window.__us || []).join(',')"
            + " + '|overlay=' + typeof window.overlay);</script></body></html>");
        wait(() => rejDocs.Count >= 1 || rejFailed, 25000);
        var r1 = latest(rejDocs, 1);
        // The seam fakes the ANSWER (a real browser will not refuse a script on
        // demand), so the script itself is registered and runs: what is proved
        // is the library's reaction - a warning, no failure, the rest registered
        // in order and the first navigation released - not the browser's.
        check("U15 a refused registration is a warning: the overlay does not fail, the page loads, the following scripts are still registered in order and the first navigation was released",
            !rejFailed && get(r1, "top") == "P,Q,R" && Program.WarningContains("user script 1 was rejected"),
            get(r1, "top") + " / failed=" + rejFailed + " / warned=" + Program.WarningContains("user script 1 was rejected"));
        check("U16 the shim is still installed after a user script was refused (this row cannot tell the two registrations apart on its own: the seam only touches the user-script completion)", get(r1, "overlay") == "object", get(r1, "overlay"));
        seam.SetValue(null, false);
        rej.Dispose();
        Thread.Sleep(300);

        // ---- what cannot be used is skipped, loudly ---------------------------
        Program.ClearLog();
        var scripts = new List<UserScript>
        {
            null,
            new UserScript(""),
            new UserScript("   "),
            new UserScript("(window.__us = window.__us || []).push('first');"),
            new UserScript(bigScript()),
            new UserScript(new string(' ', OverlayOptions.MaxUserScriptLength) + "1"),
            new UserScript("1") { Origins = new[] { "nonsense" } },
        };
        int exactly = scripts[4].Source.Length;
        for (int i = 0; i < OverlayOptions.MaxUserScripts + 2; i++)
            scripts.Add(new UserScript("(window.__us = window.__us || []).push('n" + i + "');"));
        var limDocs = new ConcurrentQueue<string>();
        bool limFailed = false;
        var lim = WebOverlays.Create("UserScriptsLimitsProbe", new OverlayOptions { Width = 500, Height = 400, UserScripts = scripts.ToArray() });
        if (lim == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        lim.Failed += () => limFailed = true;
        lim.MessageReceived += m => { if (m.StartsWith("doc:")) limDocs.Enqueue(m.Substring(4)); };
        lim.LoadHtml("<!doctype html><html><body><script>window.chrome.webview.postMessage('doc:count=' + (window.__us || []).length"
            + " + '|top=' + (window.__us || []).join(','));</script></body></html>");
        wait(() => limDocs.Count >= 1 || limFailed, 30000);
        var l1 = latest(limDocs, 1);
        string[] ran = get(l1, "top").Split(',');
        Console.WriteLine("limits: source of the biggest accepted script = " + exactly + " characters; ran " + ran.Length);
        check("U17 null, empty and blank entries, an entry over the length limit and one whose origins are all unusable are skipped, each with a warning",
            Program.WarningContains("user script 1 has no source") && Program.WarningContains("user script 2 has no source")
            && Program.WarningContains("user script 3 has no source") && Program.WarningContains("user script 6 is skipped: its source is")
            && Program.WarningContains("user script 7 is skipped: none of its origins is valid"),
            "see the warnings above");
        check("U18 a script of exactly the length limit is accepted and runs",
            exactly == OverlayOptions.MaxUserScriptLength && ran.Length > 1 && ran[1] == "big", exactly + " / " + get(l1, "top").Substring(0, Math.Min(40, get(l1, "top").Length)));
        check("U19 at most MaxUserScripts are used, in order, the surplus is skipped with a warning, and the first navigation was released after the last registration",
            !limFailed && ran.Length == OverlayOptions.MaxUserScripts && ran[0] == "first" && ran[ran.Length - 1] == "n" + (OverlayOptions.MaxUserScripts - 3)
            && Program.WarningContains("at most " + OverlayOptions.MaxUserScripts + " user scripts"),
            "ran=" + ran.Length + " last=" + ran[ran.Length - 1]);
        lim.Dispose();
        Thread.Sleep(300);

        // ---- a navigation the mod starts itself is not ahead of the scripts -----
        // The shape the library documents as usual: a Ready handler that
        // posts the page. The view exists and the shim is still unconfirmed
        // at that moment, so every registration must already be issued.
        string readyHtml = "<!doctype html><html><body><script>window.chrome.webview.postMessage('doc:top=' + (window.__us || []).join(',')"
            + " + '|overlay=' + typeof window.overlay);</script></body></html>";
        UserScript[] three()
        {
            return new[]
            {
                new UserScript("(window.__us = window.__us || []).push('a');"),
                new UserScript("(window.__us = window.__us || []).push('b');"),
                new UserScript("(window.__us = window.__us || []).push('c');"),
            };
        }
        var readyDocs = new ConcurrentQueue<string>();
        var ready = WebOverlays.Create("UserScriptsReadyLoadProbe", new OverlayOptions { Width = 400, Height = 300, UserScripts = three() });
        if (ready == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        ready.MessageReceived += m => { if (m.StartsWith("doc:")) readyDocs.Enqueue(m.Substring(4)); };
        ready.Ready += () => ready.LoadHtml(readyHtml);
        wait(() => readyDocs.Count >= 1, 25000);
        var rd1 = latest(readyDocs, 1);
        check("U21 LoadHtml from the Ready handler (after the view exists, before the browser confirmed the registrations) still sees all three scripts, in order, and the shim",
            get(rd1, "top") == "a,b,c" && get(rd1, "overlay") == "object", get(rd1, "top") + " / " + get(rd1, "overlay"));
        ready.Dispose();
        Thread.Sleep(300);

        var readyNavDocs = new ConcurrentQueue<string>();
        File.WriteAllText(Path.Combine(folder, "ready.html"), readyHtml);
        var readyNav = WebOverlays.Create("UserScriptsReadyNavigateProbe", new OverlayOptions
        {
            Width = 400, Height = 300,
            VirtualHosts = new[] { new VirtualHost("us.assets", folder) },
            UserScripts = three(),
        });
        if (readyNav == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        readyNav.MessageReceived += m => { if (m.StartsWith("doc:")) readyNavDocs.Enqueue(m.Substring(4)); };
        readyNav.Ready += () => readyNav.Navigate("https://us.assets/ready.html");
        wait(() => readyNavDocs.Count >= 1, 25000);
        var rn1 = latest(readyNavDocs, 1);
        check("U22 Navigate from the Ready handler sees all three scripts, in order, and the shim",
            get(rn1, "top") == "a,b,c" && get(rn1, "overlay") == "object", get(rn1, "top") + " / " + get(rn1, "overlay"));
        readyNav.Dispose();
        Thread.Sleep(300);

        // ---- a warning names the entry the mod wrote -----------------------------
        Program.ClearLog();
        seam.SetValue(null, true);
        var labDocs = new ConcurrentQueue<string>();
        var lab = WebOverlays.Create("UserScriptsLabelProbe", new OverlayOptions
        {
            Width = 400, Height = 300,
            UserScripts = new[] { null, new UserScript("(window.__us = window.__us || []).push('goodA');"), new UserScript("(window.__us = window.__us || []).push('goodB');") },
        });
        if (lab == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        lab.MessageReceived += m => { if (m.StartsWith("doc:")) labDocs.Enqueue(m.Substring(4)); };
        lab.LoadHtml(readyHtml);
        wait(() => labDocs.Count >= 1, 25000);
        check("U23 with entry 1 skipped, the refusal of the first registered script names entry 2 (its place in the mod's array), not its place among the usable ones",
            Program.WarningContains("user script 1 has no source") && Program.WarningContains("user script 2 was rejected")
            && !Program.WarningContains("user script 1 was rejected"), "see the warnings above");
        seam.SetValue(null, false);
        lab.Dispose();
        Thread.Sleep(300);

        // ---- origin entries as the browser spells them ----------------------------
        Program.ClearLog();
        var normDocs = new ConcurrentQueue<string>();
        var norm = WebOverlays.Create("UserScriptsOriginProbe", new OverlayOptions
        {
            Width = 400, Height = 300,
            VirtualHosts = new[] { new VirtualHost("us.assets", folder) },
            UserScripts = new[]
            {
                new UserScript("(window.__us = window.__us || []).push('D443');") { Origins = new[] { "https://us.assets:443" } },
                new UserScript("(window.__us = window.__us || []).push('P8443');") { Origins = new[] { "https://us.assets:8443" } },
                new UserScript("(window.__us = window.__us || []).push('UI');") { Origins = new[] { "https://user@us.assets" } },
                new UserScript("(window.__us = window.__us || []).push('IDN');") { Origins = new[] { "https://b" + (char)0xFC + "cher.example" } },
            },
        });
        if (norm == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        norm.MessageReceived += m => { if (m.StartsWith("doc:")) normDocs.Enqueue(m.Substring(4)); };
        norm.Navigate("https://us.assets/ready.html");
        wait(() => normDocs.Count >= 1, 25000);
        var n1 = latest(normDocs, 1);
        check("U24 the default port in an entry is ignored (runs), another port does not match, an entry with user info is refused with a warning, an internationalised host is accepted (spelled as punycode) without a warning",
            get(n1, "top") == "D443" && Program.WarningContains("user script 3: the origin")
            && !Program.WarningContains("user script 4: the origin") && Program.WarningContains("user script 3 is skipped: none of its origins is valid"),
            get(n1, "top"));
        norm.Dispose();
        Thread.Sleep(300);

        // ---- an IPv6 literal, and an empty list ----------------------------------
        // A page served from [::1] (a socket of the probe's own, loopback only)
        // reports window.origin with brackets; the entry has to be spelled the
        // same way after the library parsed it, whatever form the mod used.
        Program.ClearLog();
        var v6Listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.IPv6Loopback, 0);
        v6Listener.Start();
        int v6Port = ((System.Net.IPEndPoint)v6Listener.LocalEndpoint).Port;
        var v6Thread = new System.Threading.Thread(() =>
        {
            const string body = "<!doctype html><html><body><script>window.chrome.webview.postMessage('doc:origin=' + window.origin"
                + " + '|top=' + (window.__us || []).join(','));</script></body></html>";
            byte[] payload = System.Text.Encoding.UTF8.GetBytes(body);
            byte[] head = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: " + payload.Length + "\r\nConnection: close\r\n\r\n");
            try
            {
                while (true)
                {
                    using (var client = v6Listener.AcceptTcpClient())
                    {
                        var stream = client.GetStream();
                        // A preconnect socket that sends nothing must not hold up the real request.
                        stream.ReadTimeout = 1000;
                        var buffer = new byte[4096];
                        try { int read = stream.Read(buffer, 0, buffer.Length); if (read < 0) return; } catch { }
                        stream.Write(head, 0, head.Length);
                        stream.Write(payload, 0, payload.Length);
                    }
                }
            }
            catch { }
        }) { IsBackground = true };
        v6Thread.Start();
        string v6Origin = "http://[::1]:" + v6Port;
        var v6Docs = new ConcurrentQueue<string>();
        var v6 = WebOverlays.Create("UserScriptsIPv6Probe", new OverlayOptions
        {
            Width = 400, Height = 300,
            AllowedOrigins = new[] { v6Origin },
            UserScripts = new[]
            {
                new UserScript("(window.__us = window.__us || []).push('six');") { Origins = new[] { v6Origin } },
                new UserScript("(window.__us = window.__us || []).push('long');") { Origins = new[] { "HTTP://[0:0:0:0:0:0:0:1]:" + v6Port + "/ignored" } },
                new UserScript("(window.__us = window.__us || []).push('other');") { Origins = new[] { "http://[::2]:" + v6Port } },
                new UserScript("(window.__us = window.__us || []).push('empty');") { Origins = new string[0] },
                new UserScript("(window.__us = window.__us || []).push('any');"),
            },
        });
        if (v6 == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        v6.MessageReceived += m => { if (m.StartsWith("doc:")) v6Docs.Enqueue(m.Substring(4)); };
        v6.Navigate(v6Origin + "/index.html");
        wait(() => v6Docs.Count >= 1, 25000);
        var v1 = latest(v6Docs, 1);
        MethodInfo originOf = typeof(WebOverlays).Assembly.GetType("WebOverlay.OverlayWindow")
            .GetMethod("userScriptOrigin", BindingFlags.NonPublic | BindingFlags.Static);
        string computed = (string)originOf.Invoke(null, new object[] { v6Origin });
        string computedZone = (string)originOf.Invoke(null, new object[] { "http://[FE80::1%25eth0]:" + v6Port });
        string computedLong = (string)originOf.Invoke(null, new object[] { "HTTP://[0:0:0:0:0:0:0:1]:" + v6Port + "/ignored" });
        check("U25 an IPv6 entry is compared as the page reports it: the library's own spelling equals the window.origin of a page served from [::1] (bracketed, lower case), the long spelling of the same address too, a zone id is cut, [::2] does not match",
            computed == get(v1, "origin") && computedLong == get(v1, "origin") && get(v1, "origin") == v6Origin
            && computedZone == "http://[fe80::1]:" + v6Port && get(v1, "top") == "six,long,any",
            "page " + get(v1, "origin") + ", library " + computed + " / " + computedLong + ", ran " + get(v1, "top"));
        int skippedLines = Program.AllWarnings().Count(l => l.Contains("user script 4 is skipped"));
        check("U26 an explicit empty Origins array means no origin: the script is not registered, one warning names it (fail closed); null means any origin (any ran)",
            !get(v1, "top").Contains("empty") && get(v1, "top").Contains("any") && skippedLines == 1,
            "warnings naming entry 4: " + skippedLines + ", ran " + get(v1, "top"));
        // ---- the spelling does not depend on the runtime ---------------------
        // Uri.Host spells an IPv6 literal differently per runtime (expanded on
        // .NET Framework 4.8, short on .NET 9). The library parses the address
        // itself; the strings below are the URL Standard's serialisation, the
        // one window.origin uses.
        Type spelling = typeof(WebOverlays).Assembly.GetType("WebOverlay.HostSpelling");
        MethodInfo ipv6 = spelling.GetMethod("Ipv6", BindingFlags.Public | BindingFlags.Static);
        string S(string text) => (string)ipv6.Invoke(null, new object[] { text });
        var spellings = new (string In, string Want)[]
        {
            ("[0000:0000:0000:0000:0000:0000:0000:0001]", "[::1]"),
            ("[FE80:0000:0000:0000:0000:0000:0000:0001]", "[fe80::1]"),
            ("[FE80::1%eth0]", "[fe80::1]"),
            ("FE80::1%25eth0", "[fe80::1]"),
            ("::ffff:1.2.3.4", "[::ffff:102:304]"),
            ("[::1.2.3.4]", "[::102:304]"),
            ("1::", "[1::]"),
            ("::", "[::]"),
            ("[::1]", "[::1]"),
            ("1:0:0:2:0:0:0:3", "[1:0:0:2::3]"),
            ("2001:DB8:0:0:1:0:0:1", "[2001:db8::1:0:0:1]"),
            ("1:0:2:3:4:5:6:7", "[1:0:2:3:4:5:6:7]"),
            ("0:0:2:0:0:0:0:3", "[0:0:2::3]"),
            ("1.2.3.4", null),
            ("example", null),
            ("", null),
        };
        var wrong = new List<string>();
        foreach (var pair in spellings)
        {
            string got = S(pair.In);
            if (got != pair.Want)
                wrong.Add("'" + pair.In + "' -> " + (got ?? "null") + " (want " + (pair.Want ?? "null") + ")");
        }
        string pageHost = get(v1, "origin") != null && get(v1, "origin").StartsWith("http://") ? get(v1, "origin").Substring(7) : "";
        pageHost = pageHost.Substring(0, pageHost.LastIndexOf(':') < 0 ? 0 : pageHost.LastIndexOf(':'));
        check("U27 the IPv6 spelling is the URL Standard's on every runtime: expanded, upper case, zone id, embedded IPv4, '1::', '::', runs of zeros (first longest, never a single zero) all come out as the strings a browser reports; what is no IPv6 address gives null; for [::1] it equals the page's own window.origin host",
            wrong.Count == 0 && S("0:0:0:0:0:0:0:1") == pageHost,
            wrong.Count == 0 ? "all " + spellings.Length + " as expected; page host " + pageHost + "; this runtime's Uri.Host for [::1]: " + new Uri("http://[::1]:80").Host
                : string.Join("; ", wrong));
        MethodInfo keyOfRequest = typeof(WebOverlays).Assembly.GetType("WebOverlay.CertificateRules")
            .GetMethod("KeyOfRequest", BindingFlags.Public | BindingFlags.Static);
        MethodInfo originOfUri = spelling.GetMethod("Origin", BindingFlags.Public | BindingFlags.Static);
        string key(string uri) => (string)keyOfRequest.Invoke(null, new object[] { uri });
        string origin(string uri) => (string)originOfUri.Invoke(null, new object[] { new Uri(uri) });
        string script(string uri) => (string)originOf.Invoke(null, new object[] { uri });
        check("U28 the three places that spell an origin agree on one string for every way of writing an address: the certificate key and its log text, the navigation filter's origin and the user-script origin",
            key("https://[FE80:0000:0000:0000:0000:0000:0000:0001]:6969/x") == "[fe80::1]:6969"
            && key("https://[::FFFF:1.2.3.4]/") == "[::ffff:102:304]:443"
            && origin("http://[0:0:0:0:0:0:0:1]:8080/p") == "http://[::1]:8080"
            && origin("https://[1:0:0:2:0:0:0:3]/") == "https://[1:0:0:2::3]"
            && origin("http://example.com:81/p") == "http://example.com:81"
            && script("http://[0000:0000:0000:0000:0000:0000:0000:0001]:8080") == "http://[::1]:8080"
            && script("https://[::ffff:1.2.3.4]:443") == "https://[::ffff:102:304]"
            && script("http://[1::]:81") == "http://[1::]:81",
            key("https://[FE80:0000:0000:0000:0000:0000:0000:0001]:6969/x") + " | " + key("https://[::FFFF:1.2.3.4]/") + " | "
            + origin("http://[0:0:0:0:0:0:0:1]:8080/p") + " | " + script("https://[::ffff:1.2.3.4]:443"));
        v6.Dispose();
        v6Listener.Stop();
        Thread.Sleep(300);

        // ---- nothing asked, nothing changes -------------------------------------
        var plainDocs = new ConcurrentQueue<string>();
        var plain = WebOverlays.Create("UserScriptsNoneProbe", new OverlayOptions { Width = 400, Height = 300, UserScripts = new UserScript[0] });
        if (plain == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        plain.MessageReceived += m => { if (m.StartsWith("doc:")) plainDocs.Enqueue(m.Substring(4)); };
        plain.LoadHtml("<!doctype html><html><body><script>window.chrome.webview.postMessage('doc:us=' + typeof window.__us + '|overlay=' + typeof window.overlay);</script></body></html>");
        wait(() => plainDocs.Count >= 1, 25000);
        var p1 = latest(plainDocs, 1);
        check("U20 an empty list is the same as none: the page loads, the shim is there, no marks",
            get(p1, "us") == "undefined" && get(p1, "overlay") == "object", get(p1, "us") + " / " + get(p1, "overlay"));
        plain.Dispose();
        Thread.Sleep(300);
        try { Directory.Delete(folder, true); } catch { }
        finish();
    }
}
