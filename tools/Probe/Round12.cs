using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using WebOverlay;

// channels-shim: the three defects of the page shim (window.overlay), 1.13.0.
//
//   1. delivery iterated the live handler list, so a handler that called
//      overlay.off on itself made its neighbour miss the message;
//   2. an error thrown by a handler or a responder was swallowed;
//   3. overlay.send / request / a responder's answer turned an object into
//      "[object Object]".
//
// No input of any kind: the page is driven by Post, and what it says comes
// back over the channel and the raw bridge. Page diagnostics are switched on,
// because "the error reaches the diagnostics path" is one of the claims; the
// switch is put back at the end.
internal static partial class NewApi
{
    internal static void ChannelsShim()
    {
        var channel = new ConcurrentQueue<string>();   // "channel|payload"
        var raw = new ConcurrentQueue<string>();
        bool loaded = false, failed = false;

        Program.SetPageDiagnostics(true);
        Program.ClearLog();

        var overlay = WebOverlays.Create("ChannelShimProbe", new OverlayOptions { Width = 500, Height = 400 });
        if (overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        overlay.Failed += () => failed = true;
        overlay.PageLoaded += () => loaded = true;
        overlay.ChannelMessage += (c, p) => channel.Enqueue(c + "|" + (p ?? "<null>"));
        overlay.MessageReceived += m => raw.Enqueue(m);
        overlay.OnRequest("mod-obj", p => "got:" + p);

        overlay.LoadHtml(@"<!doctype html><html><body><script>
          window.onerror = function (msg) { window.chrome.webview.postMessage('onerror:' + msg); };
          function log(s) { overlay.send('log', s); }

          // 1. delivery over a copy
          var a = function (p) { log('a:' + p); overlay.off('t1', a); };
          var b = function (p) { log('b:' + p); };
          var c = function (p) { log('c:' + p); };
          overlay.on('t1', a); overlay.on('t1', b); overlay.on('t1', c);
          var x = function (p) { log('x:' + p); overlay.off('t1b', y); };
          var y = function (p) { log('y:' + p); };
          var z = function (p) { log('z:' + p); };
          overlay.on('t1b', x); overlay.on('t1b', y); overlay.on('t1b', z);

          // 2. errors
          overlay.on('t2', function () { throw new Error('probe-throw-1'); });
          overlay.on('t2', function () { throw 'probe-plain-string'; });
          overlay.on('t2', function (p) { log('h3:' + p); });
          overlay.on('t3', function () { throw new Error('probe-latest-throw'); }, { latest: true });
          overlay.onRequest('throws', function () { throw new Error('probe-responder-throw'); });
          overlay.onRequest('rejects', function () { return Promise.reject(new Error('probe-responder-reject')); });
          overlay.onRequest('quiet', function () { return 'fine'; });

          // 3. payloads
          overlay.onRequest('obj', function () { return { ok: true, n: [1, 2] }; });
          overlay.onRequest('arr', function () { return [1, 'two', null]; });
          overlay.onRequest('echo', function (p) { return p; });
          overlay.on('sendall', function () {
            overlay.send('s-obj', { a: 1 });
            overlay.send('s-arr', [1, 2, 3]);
            overlay.send('s-str', 'x');
            overlay.send('s-num', 5);
            overlay.send('s-bool', false);
            overlay.send('s-null', null);
            overlay.send('s-undef');
            overlay.send('s-nested', { a: [1, { b: null }], c: 'q""é' });
            overlay.send('s-nullproto', Object.assign(Object.create(null), { k: 1 }));
            var d = new Date(0);
            overlay.send('s-date', d);
            overlay.send('s-date-ref', String(d));
            overlay.send('s-class', new (function P() { this.toString = function () { return 'P!'; }; })());
            overlay.send('s-map', new Map());
            var f = document.createElement('iframe');
            document.body.appendChild(f);
            var other = new f.contentWindow.Object(); other.z = 1;
            overlay.send('s-realm-obj', other);
            overlay.send('s-realm-arr', new f.contentWindow.Array(1, 2));
            overlay.send('s-sent', 'done');
          });
          overlay.on('cyclic', function () {
            var cyc = {}; cyc.self = cyc;
            var threw = false;
            try { overlay.send('s-cyc', cyc); } catch (e) { threw = true; }
            var big = false;
            try { overlay.send('s-big', { n: 1 }); overlay.send('s-bigint', { n: BigInt(1) }); } catch (e) { big = true; }
            var np = Object.create(null); np.self = np;
            try { overlay.send('s-cyc-np', np); } catch (e) { threw = true; }
            overlay.send('cyc-done', 'threw=' + threw + ',bigthrew=' + big);
          });
          overlay.on('asks', function () {
            overlay.request('mod-obj', { q: [1, 2] }).then(function (v) { log('req:' + v); });
          });
          overlay.on('frame', function () {
            // An iframe without a source: up to 1.13.0 the library refused
            // to navigate a frame to about:srcdoc (allowed since, rows
            // 288-299), and a blank one is what a page builds.
            var f = document.createElement('iframe');
            document.body.appendChild(f);
            var w = f.contentWindow;
            var has = typeof w.overlay;
            var same = has === 'object' && w.top.overlay === window.overlay;
            overlay.send('frame-result', has + ',' + same);
            // What a blank frame posts is dropped by the source filter, by
            // design and as before; this proves the shim's code paths run
            // there (on/off, text() with JSON and with its fallbacks), not delivery.
            var threw = false;
            try { w.overlay.send('frame-send', { fr: 1 }); } catch (e) { threw = true; }
            var frameErr = 0;
            w.onerror = function () { frameErr++; };
            var fh = function () {};
            try { w.overlay.on('frame-ch', fh); w.overlay.off('frame-ch', fh); w.overlay.send('frame-obj', { fr: 2 }); } catch (e) { threw = true; }
            // Only the cyclic object may raise errors in the frame: the
            // stringify failure and the missing toString, two reports.
            var np2 = Object.create(null); np2.self = np2;
            try { w.overlay.send('frame-cyc', np2); } catch (e) { threw = true; }
            overlay.send('frame-threw', String(threw));
            setTimeout(function () { overlay.send('frame-err', String(frameErr)); }, 300);
          });
          window.chrome.webview.postMessage('plain hello');
          window.chrome.webview.postMessage(JSON.stringify({ hello: 'json' }));
        </script></body></html>");

        wait(() => loaded || failed, 25000);
        check("S1 the page loaded", loaded && !failed, "loaded=" + loaded + " failed=" + failed);
        Thread.Sleep(500);

        Func<IEnumerable<string>> logs = () => channel.ToArray().Where(e => e.StartsWith("log|")).Select(e => e.Substring(4));
        Func<string, string> pay = name =>
        {
            string prefix = name + "|";
            string hit = channel.ToArray().FirstOrDefault(e => e.StartsWith(prefix));
            return hit == null ? "<none>" : hit.Substring(prefix.Length);
        };
        Func<string, bool> logged = s => logs().Contains(s);
        Func<string> dumpLog = () => string.Join(",", logs().ToArray());
        Func<string, bool> pageError = needle => raw.ToArray().Any(m => m.StartsWith("onerror:") && m.Contains(needle));
        Func<string> dumpRaw = () => string.Join(" / ", raw.ToArray());

        // ---- 1 --------------------------------------------------------------
        overlay.Post("t1", "1");
        overlay.Post("t1", "2");
        wait(() => logged("c:2"), 5000);
        check("S2 a handler that removes itself does not make its neighbour miss the message",
            dumpLog() == "a:1,b:1,c:1,b:2,c:2", dumpLog());

        overlay.Post("t1b", "1");
        overlay.Post("t1b", "2");
        wait(() => logged("z:2"), 5000);
        check("S3 a handler that removes its neighbour: the neighbour still gets this message, not the next",
            dumpLog().EndsWith("x:1,y:1,z:1,x:2,z:2"), dumpLog());

        // ---- 2 --------------------------------------------------------------
        overlay.Post("t2", "go");
        wait(() => logged("h3:go") && pageError("probe-plain-string") && pageError("probe-throw-1"), 5000);
        check("S4 a handler that throws does not stop the next one", logged("h3:go"), dumpLog());
        check("S5 the error reaches window.onerror, an Error and a bare string alike",
            pageError("probe-throw-1") && pageError("probe-plain-string"), dumpRaw());
        wait(() => Program.LogContains("probe-throw-1") && Program.LogContains("probe-plain-string"), 5000);
        check("S6 and the library's page diagnostics report it",
            Program.LogContains("probe-throw-1") && Program.LogContains("probe-plain-string"),
            string.Join(" | ", Program.LogMatching("page (").ToArray()));

        overlay.Post("t3", "go");
        wait(() => pageError("probe-latest-throw"), 5000);
        check("S7 a latest-only handler's error is reported too", pageError("probe-latest-throw"), dumpRaw());

        string thrown = "pending", rejected = "pending", quiet = "pending";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long tThrown = -1, tRejected = -1;
        overlay.Request("throws", "", v => { thrown = v; tThrown = sw.ElapsedMilliseconds; });
        overlay.Request("rejects", "", v => { rejected = v; tRejected = sw.ElapsedMilliseconds; });
        overlay.Request("quiet", "", v => quiet = v);
        wait(() => thrown != "pending" && rejected != "pending" && quiet != "pending", 5000);
        wait(() => pageError("probe-responder-throw") && pageError("probe-responder-reject"), 5000);
        check("S8 a throwing or rejecting responder still answers null at once, an ordinary one is untouched",
            thrown == null && rejected == null && quiet == "fine"
            && tThrown >= 0 && tThrown < 2000 && tRejected >= 0 && tRejected < 2000,
            "throws=" + (thrown ?? "<null>") + " rejects=" + (rejected ?? "<null>") + " quiet=" + quiet
            + " after " + tThrown + "/" + tRejected + " ms (the request deadline is 5000)");
        check("S9 and the responder's error is reported to the page",
            pageError("probe-responder-throw") && pageError("probe-responder-reject"), dumpRaw());

        // ---- 3 --------------------------------------------------------------
        overlay.Post("sendall", "");
        wait(() => channel.ToArray().Any(e => e == "s-sent|done"), 5000);
        check("S10 a plain object arrives as JSON", pay("s-obj") == "{\"a\":1}", pay("s-obj"));
        check("S11 an array arrives as JSON, no longer comma-joined", pay("s-arr") == "[1,2,3]", pay("s-arr"));
        check("S12 strings, numbers and booleans are as before; null and undefined are null",
            pay("s-str") == "x" && pay("s-num") == "5" && pay("s-bool") == "false"
            && pay("s-null") == "<null>" && pay("s-undef") == "<null>",
            pay("s-str") + "," + pay("s-num") + "," + pay("s-bool") + "," + pay("s-null") + "," + pay("s-undef"));
        check("S13 nesting and escaping survive", pay("s-nested") == "{\"a\":[1,{\"b\":null}],\"c\":\"q\\\"é\"}", pay("s-nested"));
        check("S14 an object without a prototype is plain", pay("s-nullproto") == "{\"k\":1}", pay("s-nullproto"));
        check("S15 a Date, a class instance and a Map keep String(v)",
            pay("s-date") == pay("s-date-ref") && pay("s-date") != "<none>"
            && pay("s-class") == "P!" && pay("s-map") == "[object Map]",
            pay("s-date") + " / " + pay("s-class") + " / " + pay("s-map"));
        check("S16 an object or array made in another frame is plain as well",
            pay("s-realm-obj") == "{\"z\":1}" && pay("s-realm-arr") == "[1,2]",
            pay("s-realm-obj") + " / " + pay("s-realm-arr"));

        overlay.Post("cyclic", "");
        wait(() => pay("cyc-done") != "<none>", 5000);
        wait(() => pageError("circular") && pageError("BigInt"), 5000);
        check("S17 a cyclic object and a BigInt do not throw in the page and arrive as String(v)",
            pay("cyc-done") == "threw=false,bigthrew=false" && pay("s-cyc") == "[object Object]"
            && pay("s-bigint") == "[object Object]" && pay("s-cyc-np") == "[object Object]" && pay("s-big") == "{\"n\":1}",
            pay("cyc-done") + " / " + pay("s-cyc") + " / " + pay("s-bigint") + " / " + pay("s-big"));
        check("S18 and the serialisation error is reported to the page",
            pageError("circular") && pageError("BigInt"), dumpRaw());

        overlay.Post("asks", "");
        wait(() => logs().Any(s => s.StartsWith("req:")), 5000);
        check("S19 a request payload that is an object reaches the mod as JSON",
            logged("req:got:{\"q\":[1,2]}"), dumpLog());

        string objAnswer = "pending", arrAnswer = "pending";
        overlay.Request("obj", "", v => objAnswer = v);
        overlay.Request("arr", "", v => arrAnswer = v);
        wait(() => objAnswer != "pending" && arrAnswer != "pending", 5000);
        check("S20 a responder's object or array answer reaches the mod as JSON",
            objAnswer == "{\"ok\":true,\"n\":[1,2]}" && arrAnswer == "[1,\"two\",null]",
            (objAnswer ?? "<null>") + " / " + (arrAnswer ?? "<null>"));

        string echoed = "pending";
        overlay.Request("echo", "plain text", v => echoed = v);
        wait(() => echoed != "pending", 5000);
        check("S21 a string payload and answer are untouched", echoed == "plain text", echoed ?? "<null>");

        overlay.Post("frame", "");
        wait(() => pay("frame-result") != "<none>", 5000);
        wait(() => pay("frame-err") != "<none>", 5000);
        check("S22 the shim is valid in a same-origin iframe: top.overlay is reachable, on/off/send run without a throw, only the cyclic object's two reports reach the frame's onerror (delivery from a blank frame is not proven)",
            pay("frame-result") == "object,true" && pay("frame-threw") == "false" && pay("frame-err") == "2",
            pay("frame-result") + " / threw=" + pay("frame-threw") + " / err=" + pay("frame-err"));

        // ---- the protocol stays out of the plain event ------------------------
        Thread.Sleep(300);
        string[] rawNow = raw.ToArray();
        check("S23 plain messages still arrive untouched",
            rawNow.Contains("plain hello") && rawNow.Contains("{\"hello\":\"json\"}"), dumpRaw());
        check("S24 protocol traffic - objects, arrays, errors, answers - never reaches the plain message event",
            !rawNow.Any(m => m.Contains("__wo")), dumpRaw());

        overlay.Dispose();
        Thread.Sleep(300);
        Program.SetPageDiagnostics(false);
        finish();
    }
}
