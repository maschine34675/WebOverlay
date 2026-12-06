using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using WebOverlay;

// cert-accept: OverlayOptions.AcceptCertificates (1.13.0), a server with a
// self-signed certificate that the browser refuses.
//
// Everything here is in this process. The servers are TcpListeners on
// 127.0.0.1 with an ephemeral port, speaking just enough HTTP/1.1 over an
// SslStream; each one has a certificate of its own made with
// CertificateRequest and kept in memory (exported to PFX bytes and loaded
// again, because SChannel wants a key it can use). No certificate is added to
// any store and nothing is trusted. SChannel needs a key it can open, so the
// private key lives in a key container file of the user's profile for as long
// as its certificate object does; disposing the object (at the end, or by the
// process-exit hook when the mode ends early) removes it. The servers are
// stopped at the end.
//
// Ledger rows (docs/FAULT-TESTS.md): C0 204, C1 205, C2 206, C2b 207, C2c 208,
// C2d 209, C2e 210, C3 211, C3b 212, C4 213, C4b 214, C5 215, C6 216, C6c 217,
// C7 218, C8 219, M0 220, M1 221, M2 222, M3 223, M4 224, M5 225, M6 226,
// C9 267.
// The cert-iframe mode (Round17.cs) reuses CertServer below and adds pages and
// request heads to it; rows 277 onward.
//
// The rows that matter for the browser's memory of an accepted certificate
// (M rows) are order-dependent on purpose: each earlier scenario uses a
// certificate of its own, so the browser has nothing cached for it when its
// row runs. No input of any kind.

/// <summary>A TLS server on the loopback address, serving what the probe's pages ask for.</summary>
internal sealed class CertServer : IDisposable
{
    private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
    private readonly X509Certificate2 certificate;
    private volatile bool stopped;
    private int handshakes, handshakeFailures;
    private readonly ConcurrentQueue<string> requests = new ConcurrentQueue<string>();

    public int Port { get; }
    public string Authority => "127.0.0.1:" + Port;
    public string Url => "https://" + Authority + "/";
    public X509Certificate2 Certificate => certificate;
    public int Handshakes => Volatile.Read(ref handshakes);
    public int HandshakeFailures => Volatile.Read(ref handshakeFailures);
    public int RequestCount => requests.Count;
    public bool Saw(string path) => requests.Contains(path);
    public int Count(string path) => requests.Count(r => r == path);

    /// <summary>Extra pages (path to HTML) a mode adds, served before the built-in routes (cert-iframe).</summary>
    public readonly ConcurrentDictionary<string, string> HtmlRoutes = new ConcurrentDictionary<string, string>();

    /// <summary>The request head of the last request for each path, as the browser sent it (cert-iframe reads Sec-Fetch-Dest from it).</summary>
    public readonly ConcurrentDictionary<string, string> Heads = new ConcurrentDictionary<string, string>();

    /// <summary>What a page of this server reports about it, as the JSON the page posts.</summary>
    public string CrossTarget;

    public CertServer(X509Certificate2 certificate)
    {
        this.certificate = certificate;
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        new Thread(acceptLoop) { IsBackground = true, Name = "cert-server-" + Port }.Start();
    }

    /// <summary>
    /// A self-signed server certificate for 127.0.0.1 and localhost, as the
    /// kind of certificate SPT's own server presents: RSA, SHA-256, a name
    /// that matches, trusted by nobody.
    /// </summary>
    public static X509Certificate2 MakeCertificate(string name)
    {
        using (RSA key = RSA.Create(2048))
        {
            var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Loopback);
            names.AddDnsName("localhost");
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            using (X509Certificate2 selfSigned = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30)))
            {
                // Export and load again: SslStream on Windows needs a key
                // SChannel can open, which the in-memory one is not. The key
                // is a temporary container (no PersistKeySet) that goes when the
                // certificate is disposed, and no store is touched.
                byte[] pfx = selfSigned.Export(X509ContentType.Pfx, "probe");
                return X509CertificateLoader.LoadPkcs12(pfx, "probe", X509KeyStorageFlags.Exportable);
            }
        }
    }

    /// <summary>The fingerprint a mod would pin: SHA-256 over the DER bytes, lower-case hex.</summary>
    public static string Fingerprint(X509Certificate2 certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.RawData)).ToLowerInvariant();

    private void acceptLoop()
    {
        while (!stopped)
        {
            TcpClient client;
            try
            {
                client = listener.AcceptTcpClient();
            }
            catch
            {
                return;
            }
            ThreadPool.UnsafeQueueUserWorkItem(_ => serve(client), null);
        }
    }

    private void serve(TcpClient client)
    {
        using (client)
        {
            SslStream tls = null;
            try
            {
                client.ReceiveTimeout = 5000;
                tls = new SslStream(client.GetStream(), false);
                tls.AuthenticateAsServer(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ClientCertificateRequired = false,
                });
                Interlocked.Increment(ref handshakes);
            }
            catch
            {
                // A browser that does not trust the certificate hangs up
                // right after the handshake: that is the refusal being observed.
                Interlocked.Increment(ref handshakeFailures);
                tls?.Dispose();
                return;
            }
            try
            {
                using (tls)
                {
                    string head = readHead(tls);
                    if (head == null)
                        return;
                    string path = head.Split(' ')[1];
                    requests.Enqueue(path.Split('?')[0]);
                    Heads[path.Split('?')[0]] = head;
                    respond(tls, path.Split('?')[0]);
                }
            }
            catch
            {
                // The page went away mid-answer.
            }
        }
    }

    private static string readHead(SslStream tls)
    {
        var buffer = new List<byte>();
        var one = new byte[1];
        while (buffer.Count < 16384)
        {
            if (tls.Read(one, 0, 1) != 1)
                return null;
            buffer.Add(one[0]);
            int n = buffer.Count;
            if (n >= 4 && buffer[n - 4] == '\r' && buffer[n - 3] == '\n' && buffer[n - 2] == '\r' && buffer[n - 1] == '\n')
                return Encoding.ASCII.GetString(buffer.ToArray());
        }
        return null;
    }

    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    private void respond(SslStream tls, string path)
    {
        string type = "text/html; charset=utf-8";
        byte[] body;
        if (HtmlRoutes.TryGetValue(path, out string extra))
        {
            send(tls, "200 OK", type, Encoding.UTF8.GetBytes(extra));
            return;
        }
        switch (path)
        {
            case "/":
                body = Encoding.UTF8.GetBytes(Page());
                break;
            case "/app.js":
                type = "application/javascript";
                body = Encoding.UTF8.GetBytes("window.__appjs = 1;");
                break;
            case "/px.png":
                type = "image/png";
                body = Png;
                break;
            case "/data.json":
                type = "application/json";
                body = Encoding.UTF8.GetBytes("{\"ok\":42}");
                break;
            case "/events":
                streamEvents(tls);
                return;
            default:
                send(tls, "404 Not Found", "text/plain", Encoding.ASCII.GetBytes("no"));
                return;
        }
        send(tls, "200 OK", type, body);
    }

    private static void send(SslStream tls, string status, string type, byte[] body)
    {
        string head = "HTTP/1.1 " + status + "\r\nContent-Type: " + type + "\r\nContent-Length: " + body.Length
            + "\r\nCache-Control: no-store\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n";
        byte[] h = Encoding.ASCII.GetBytes(head);
        tls.Write(h, 0, h.Length);
        tls.Write(body, 0, body.Length);
        tls.Flush();
    }

    private static void streamEvents(SslStream tls)
    {
        byte[] h = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\n"
            + "Cache-Control: no-store\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n");
        tls.Write(h, 0, h.Length);
        tls.Flush();
        for (int i = 1; i <= 3; i++)
        {
            byte[] e = Encoding.ASCII.GetBytes("data: event" + i + "\n\n");
            tls.Write(e, 0, e.Length);
            tls.Flush();
            Thread.Sleep(120);
        }
        Thread.Sleep(300);
    }

    /// <summary>
    /// The page: a sub-resource script, an image, a fetch, an EventSource and
    /// (when asked) a fetch to another authority. It posts what happened once
    /// everything has answered or six seconds have gone by.
    /// </summary>
    private string Page() => @"<!doctype html><meta charset=utf-8><body style='background:#223'>
<script>var R = { script: null, img: null, fetch: null, es: 0, cross: " + (CrossTarget == null ? "'none'" : "null") + @" };</script>
<img src='/px.png' onload='R.img=1' onerror='R.img=0' width=4 height=4>
<script src='/app.js'></script>
<script>
R.script = window.__appjs === 1;
fetch('/data.json').then(function (r) { return r.json(); }).then(function (j) { R.fetch = j.ok; }).catch(function () { R.fetch = 'ERR'; });
var es = new EventSource('/events');
es.onmessage = function () { R.es++; if (R.es >= 3) es.close(); };
" + (CrossTarget == null ? "" : "fetch('" + CrossTarget + @"').then(function (r) { return r.json(); }).then(function (j) { R.cross = j.ok; }).catch(function () { R.cross = 'ERR'; });") + @"
var t0 = Date.now(), sent = false;
var timer = setInterval(function () {
  var done = R.img !== null && R.fetch !== null && R.es >= 3 && R.cross !== null;
  if (sent || (!done && Date.now() - t0 < 6000)) return;
  sent = true; clearInterval(timer); es.close();
  window.chrome.webview.postMessage('rep:' + JSON.stringify(R));
}, 100);
</script></body>";

    public void Dispose()
    {
        stopped = true;
        try { listener.Stop(); } catch { }
        certificate.Dispose();
    }
}

internal static partial class NewApi
{
    private sealed class CertRun
    {
        public IWebOverlay Overlay;
        public volatile bool Loaded, Failed;
        public readonly ConcurrentQueue<string> Reports = new ConcurrentQueue<string>();
        public string Report => Reports.TryPeek(out string r) ? r : null;
        public string Field(string name)
        {
            string r = Report;
            if (r == null) return "<none>";
            Match m = Regex.Match(r, "\"" + name + "\":(\"[^\"]*\"|[^,}]*)");
            return m.Success ? m.Groups[1].Value.Trim('"') : "<absent>";
        }
    }

    private static CertRun startCertOverlay(string name, OverlayOptions options, string url)
    {
        var run = new CertRun();
        options.Width = 360;
        options.Height = 240;
        run.Overlay = WebOverlays.Create(name, options);
        if (run.Overlay == null) { Console.WriteLine("FAIL create returned null"); Environment.Exit(1); }
        run.Overlay.PageLoaded += () => run.Loaded = true;
        run.Overlay.Failed += () => run.Failed = true;
        run.Overlay.MessageReceived += m => { if (m.StartsWith("rep:")) run.Reports.Enqueue(m.Substring(4)); };
        if (url != null)
            run.Overlay.Navigate(url);
        return run;
    }

    private static void waitReport(CertRun run, int ms) => wait(() => run.Report != null || run.Failed, ms);

    private static bool pageWorks(CertRun run) =>
        run.Loaded && run.Field("script") == "true" && run.Field("img") == "1" && run.Field("fetch") == "42"
        && run.Field("es") == "3" && (run.Field("cross") == "none");

    private static OverlayOptions pinned(CertServer server, string pin, params CertServer[] more)
    {
        var origins = new List<string> { "https://" + server.Authority };
        origins.AddRange(more.Select(m => "https://" + m.Authority));
        return new OverlayOptions
        {
            AllowedOrigins = origins.ToArray(),
            AcceptCertificates = new[] { new AcceptedCertificate(server.Authority, pin) },
        };
    }

    private static int statusOf(string logLine)
    {
        Match m = Regex.Match(logLine ?? "", @"error status (-?\d+)");
        return m.Success ? int.Parse(m.Groups[1].Value) : -99;
    }

    internal static void CertAccept()
    {
        var servers = new List<CertServer>();
        // An early Environment.Exit must not leave key container files behind.
        AppDomain.CurrentDomain.ProcessExit += (sender, e) =>
        {
            foreach (CertServer s in servers.ToArray())
                try { s.Dispose(); } catch { }
        };
        Func<string, CertServer> server = name =>
        {
            var s = new CertServer(CertServer.MakeCertificate(name));
            servers.Add(s);
            return s;
        };
        Program.ClearLog();
        setDiagnose(true);
        var runs = new List<CertRun>();
        Func<CertRun, CertRun> keep = r => { runs.Add(r); return r; };

        // ---- C0: the test server itself, with a client that trusts anything ----
        CertServer s0 = server("probe-c0");
        string viaClient;
        using (var handler = new System.Net.Http.HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (m, c, ch, e) => true,
        })
        using (var http = new System.Net.Http.HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) })
        {
            try { viaClient = http.GetStringAsync(s0.Url + "data.json").GetAwaiter().GetResult(); }
            catch (Exception ex) { viaClient = "ERR " + ex.GetType().Name + ": " + ex.Message; }
        }
        check("C0 the probe's own TLS server answers an ordinary client that accepts any certificate (so what follows measures the library, not the server)",
            viaClient == "{\"ok\":42}", viaClient);

        // ---- C1: without the option the page does not load ----
        CertServer sNone = server("probe-none");
        Program.ClearLog();
        CertRun none = keep(startCertOverlay("CertNone", new OverlayOptions(), sNone.Url));
        wait(() => none.Loaded || Program.WarningContains("the page did not load"), 15000);
        Thread.Sleep(1500);
        string noneStatus = Regex.Match(string.Join(" ; ", CollectedWarnings()), @"web error status (\d+)").Groups[1].Value;
        check("C1 without AcceptCertificates a page on a server with a self-signed certificate does not load: no PageLoaded, the library logs the failed navigation with a certificate error status, no request reaches the server",
            !none.Loaded && Program.WarningContains("the page did not load") && sNone.RequestCount == 0
            && (noneStatus == "1" || noneStatus == "5"),
            "loaded=" + none.Loaded + " status=" + noneStatus + " requests=" + sNone.RequestCount + " handshakeFailures=" + sNone.HandshakeFailures);
        none.Overlay.Dispose();

        // ---- C2: option with the right pin: page, script, image, fetch and EventSource work ----
        CertServer sA = server("probe-a");
        Program.ClearLog();
        string pinA = CertServer.Fingerprint(sA.Certificate);
        CertRun a = keep(startCertOverlay("CertPinned", pinned(sA, pinA), sA.Url));
        waitReport(a, 20000);
        Console.WriteLine("report A: " + a.Report);
        string acceptedLine = CollectedLog().FirstOrDefault(l => l.Contains("accepted the certificate of " + sA.Authority));
        check("C2 with the option and the right pin the page loads, its script and image load, its fetch returns the JSON and its EventSource delivers three events",
            !a.Failed && pageWorks(a), "failed=" + a.Failed + " report=" + a.Report);
        check("C2b the server saw the page, the script, the image, the fetch and the event stream, and a TLS handshake that completed",
            sA.Saw("/") && sA.Saw("/app.js") && sA.Saw("/px.png") && sA.Saw("/data.json") && sA.Saw("/events") && sA.Handshakes > 0,
            "requests=" + sA.RequestCount + " handshakes=" + sA.Handshakes);
        int status = statusOf(acceptedLine);
        check("C2c the library read the error status from the event (slot 3): the diagnostic line names status 5 (an untrusted self-signed certificate; the probe's server always produces it, so a wrong slot would show)",
            status == 5, acceptedLine ?? "<no line>");
        check("C2d the accepted line says the entry was pinned, and no warning about a missing pin was written",
            acceptedLine != null && acceptedLine.EndsWith(", pinned.") && !acceptedLine.Contains("unpinned") && !Program.WarningContains("without a pin"), acceptedLine ?? "<no line>");
        Console.WriteLine("(info) the first load of an accepted page logged: failed-navigation warning present = "
            + Program.WarningContains("the page did not load") + "; refusal warning present = " + Program.WarningContains("refused the certificate"));
        check("C2e the page that came up is the mod's target: IsPageLoaded is true and nothing was refused",
            a.Overlay.IsPageLoaded && !Program.WarningContains("refused the certificate"), "loaded=" + a.Overlay.IsPageLoaded);

        // ---- C3: wrong pin ----
        CertServer sW = server("probe-wrong");
        CertServer sOther = server("probe-other");
        Program.ClearLog();
        CertRun wrong = keep(startCertOverlay("CertWrongPin", pinned(sW, CertServer.Fingerprint(sOther.Certificate)), sW.Url));
        wait(() => wrong.Loaded || Program.WarningContains("refused the certificate"), 15000);
        Thread.Sleep(1500);
        string refusedLine = LogLine("refused the certificate");
        check("C3 a pin that is not the server's certificate is refused: the page does not load, no request reaches the server, and the warning names the authority and the fingerprint the server really has",
            !wrong.Loaded && sW.RequestCount == 0 && refusedLine != null && refusedLine.Contains(sW.Authority)
            && refusedLine.Contains(CertServer.Fingerprint(sW.Certificate)),
            "loaded=" + wrong.Loaded + " requests=" + sW.RequestCount + " line=" + refusedLine);
        wrong.Overlay.Dispose();

        // ---- C3b/c: pin written with colons and capitals, and with spaces ----
        CertServer sF1 = server("probe-f1");
        CertServer sF2 = server("probe-f2");
        string colon = string.Join(":", Enumerable.Range(0, 32).Select(i => CertServer.Fingerprint(sF1.Certificate).Substring(2 * i, 2).ToUpperInvariant()));
        string spaced = string.Join(" ", Enumerable.Range(0, 32).Select(i => CertServer.Fingerprint(sF2.Certificate).Substring(2 * i, 2)));
        CertRun f1 = keep(startCertOverlay("CertColon", pinned(sF1, colon), sF1.Url));
        CertRun f2 = keep(startCertOverlay("CertSpaced", pinned(sF2, spaced), sF2.Url));
        waitReport(f1, 20000);
        waitReport(f2, 20000);
        check("C3b a pin written as upper-case hex with colons, and one as lower-case hex with spaces, both match the certificate",
            pageWorks(f1) && pageWorks(f2), "colon=" + pageWorks(f1) + " spaced=" + pageWorks(f2));

        // ---- C4: a second authority that is not listed ----
        CertServer s4a = server("probe-4a");
        CertServer s4b = server("probe-4b");
        s4a.CrossTarget = s4b.Url + "data.json";
        Program.ClearLog();
        // B is in AllowedOrigins - so the navigation filter would let the page go there - but not in AcceptCertificates.
        OverlayOptions both = pinned(s4a, CertServer.Fingerprint(s4a.Certificate), s4b);
        CertRun c4 = keep(startCertOverlay("CertSecond", both, s4a.Url));
        waitReport(c4, 20000);
        check("C4 the listed authority loads, but a fetch from its page to a second server (another port, another certificate, not listed) fails, and the second server never answers a request",
            c4.Loaded && c4.Field("fetch") == "42" && c4.Field("cross") == "ERR" && s4b.RequestCount == 0,
            "report=" + c4.Report + " bRequests=" + s4b.RequestCount);
        c4.Overlay.Navigate(s4b.Url);
        Thread.Sleep(4000);
        check("C4b navigating the same overlay to the second server (which the navigation filter allows) fails too: no request reaches it",
            s4b.RequestCount == 0 && s4b.Handshakes == 0, "bRequests=" + s4b.RequestCount + " bHandshakes=" + s4b.Handshakes
            + " bFailures=" + s4b.HandshakeFailures);

        // ---- C5: no pin ----
        CertServer sU = server("probe-unpinned");
        Program.ClearLog();
        CertRun u = keep(startCertOverlay("CertUnpinned", pinned(sU, null), sU.Url));
        waitReport(u, 20000);
        int pinWarnings = 0;
        foreach (string line in CollectedWarnings()) if (line.Contains("without a pin")) pinWarnings++;
        string unpinnedLine = CollectedLog().FirstOrDefault(l => l.Contains("accepted the certificate of " + sU.Authority));
        check("C5 without a pin the page loads, exactly one warning says so (naming the authority and the risk), and the acceptance is logged as unpinned",
            pageWorks(u) && pinWarnings == 1 && Program.WarningContains(sU.Authority + " without a pin")
            && unpinnedLine != null && unpinnedLine.EndsWith("unpinned."),
            "warnings=" + pinWarnings + " line=" + unpinnedLine);

        // ---- C6: entries that cannot be acted on fail at Create ----
        CertServer s6 = server("probe-6");
        var invalid = new List<KeyValuePair<string, OverlayOptions>>
        {
            new KeyValuePair<string, OverlayOptions>("authority outside AllowedOrigins (none given)",
                new OverlayOptions { AcceptCertificates = new[] { new AcceptedCertificate(s6.Authority) } }),
            new KeyValuePair<string, OverlayOptions>("authority outside AllowedOrigins (another port)",
                new OverlayOptions { AllowedOrigins = new[] { "https://127.0.0.1:1" }, AcceptCertificates = new[] { new AcceptedCertificate(s6.Authority) } }),
            new KeyValuePair<string, OverlayOptions>("allowed as http only",
                new OverlayOptions { AllowedOrigins = new[] { "http://" + s6.Authority }, AcceptCertificates = new[] { new AcceptedCertificate(s6.Authority) } }),
            new KeyValuePair<string, OverlayOptions>("a pin that is not a fingerprint",
                new OverlayOptions { AllowedOrigins = new[] { "https://" + s6.Authority }, AcceptCertificates = new[] { new AcceptedCertificate(s6.Authority, "abc123") } }),
            new KeyValuePair<string, OverlayOptions>("an empty pin",
                new OverlayOptions { AllowedOrigins = new[] { "https://" + s6.Authority }, AcceptCertificates = new[] { new AcceptedCertificate(s6.Authority, "") } }),
            new KeyValuePair<string, OverlayOptions>("no port",
                new OverlayOptions { AllowedOrigins = new[] { "https://127.0.0.1" }, AcceptCertificates = new[] { new AcceptedCertificate("127.0.0.1") } }),
            new KeyValuePair<string, OverlayOptions>("a URL instead of an authority",
                new OverlayOptions { AllowedOrigins = new[] { "https://" + s6.Authority }, AcceptCertificates = new[] { new AcceptedCertificate("https://" + s6.Authority + "/") } }),
            new KeyValuePair<string, OverlayOptions>("a wildcard host",
                new OverlayOptions { AllowedOrigins = new[] { "https://127.0.0.1:" + s6.Port }, AcceptCertificates = new[] { new AcceptedCertificate("*.0.0.1:" + s6.Port) } }),
            new KeyValuePair<string, OverlayOptions>("a null entry",
                new OverlayOptions { AcceptCertificates = new AcceptedCertificate[] { null } }),
        };
        var results = new List<string>();
        bool allRefused = true;
        foreach (var item in invalid)
        {
            Program.ClearLog();
            CertRun r = keep(startCertOverlay("CertInvalid", item.Value, s6.Url));
            wait(() => r.Failed, 8000);
            OverlayFailure kind = r.Overlay.Failure;
            bool ok = r.Failed && kind == OverlayFailure.AcceptCertificatesInvalid && !string.IsNullOrEmpty(r.Overlay.FailureMessage)
                && r.Overlay.FailureMessage.Contains("AcceptCertificates entry 1");
            results.Add(item.Key + ": " + (ok ? "ok" : "failed=" + r.Failed + " kind=" + kind));
            allRefused &= ok;
            r.Overlay.Dispose();
        }
        check("C6 an entry outside AllowedOrigins, a bad or empty pin, a missing port, a URL, a wildcard and a null entry each fail the overlay at Create with AcceptCertificatesInvalid and a message naming the entry",
            allRefused && s6.RequestCount == 0 && s6.Handshakes == 0 && s6.HandshakeFailures == 0, string.Join(" | ", results));
        Program.ClearLog();
        CertRun adv = keep(startCertOverlay("CertInvalidMsg", invalid[1].Value, null));
        wait(() => adv.Failed, 8000);
        check("C6c the message for an authority outside AllowedOrigins names the origin that is missing",
            adv.Overlay.FailureMessage != null && adv.Overlay.FailureMessage.Contains("https://" + s6.Authority + " is not in AllowedOrigins"),
            adv.Overlay.FailureMessage);
        adv.Overlay.Dispose();

        // ---- C7: the rules themselves (no browser) ----
        Type rules = typeof(WebOverlays).Assembly.GetType("WebOverlay.CertificateRules");
        MethodInfo keyOf = rules.GetMethod("KeyOfRequest", BindingFlags.Public | BindingFlags.Static);
        MethodInfo parseAuthority = rules.GetMethod("TryParseAuthority", BindingFlags.NonPublic | BindingFlags.Static);
        string K(string uri) => (string)keyOf.Invoke(null, new object[] { uri });
        object[] pa(string text) { var p = new object[] { text, null, null, null }; parseAuthority.Invoke(null, p); return p; }
        object[] p443 = pa("LocalHost:443");
        object[] pV6 = pa("[::1]:6969");
        object[] pBad = pa("127.0.0.1:0");
        bool parsed443 = (bool)parseAuthority.Invoke(null, new object[] { "LocalHost:443", null, null, null });
        check("C7 authority matching: host case-insensitive, 443 equals an address without a port, a different port, an http scheme or another host are different, an IPv6 literal works (brackets kept, long spelling and zone id normalised)",
            parsed443 && (string)p443[1] == "localhost:443" && (string)p443[2] == "https://localhost"
            && K("https://LOCALHOST/x") == "localhost:443" && K("https://localhost:443/y") == "localhost:443"
            && K("https://localhost:444/") == "localhost:444" && K("http://localhost/") == null && K("wss://localhost/") == null
            && K("https://[FE80::1%25eth0]:6969/a") == "[fe80::1]:6969" && K("https://[0:0:0:0:0:0:0:1]/") == "[::1]:443"
            && K("https://[::1]:6969/a") == (string)pV6[1] && (string)pV6[2] == "https://[::1]:6969" && (string)pV6[1] == "[::1]:6969",
            "443 key=" + p443[1] + " origin=" + p443[2] + " v6 key=" + pV6[1] + " port0 key=" + pBad[1]);

        // ---- C8: a runtime that cannot report certificate errors ----
        CertServer s8 = server("probe-c8");
        FieldInfo noEvents = typeof(WebOverlays).Assembly.GetType("WebOverlay.OverlayHost")
            .GetField("SimulateNoCertificateEvents", BindingFlags.NonPublic | BindingFlags.Static);
        Program.ClearLog();
        noEvents.SetValue(null, true);
        CertRun old = keep(startCertOverlay("CertOldRuntime", pinned(s8, CertServer.Fingerprint(s8.Certificate)), s8.Url));
        wait(() => old.Loaded || Program.WarningContains("the page did not load"), 15000);
        Thread.Sleep(1000);
        noEvents.SetValue(null, false);
        int noInterface = CollectedWarnings().Count(l => l.Contains("cannot report certificate errors"));
        check("C8 where the interface is missing the overlay works as it does without the option: no failure, the page simply does not load, nothing reaches the server, and one warning says why",
            !old.Failed && !old.Loaded && s8.RequestCount == 0 && noInterface == 1,
            "failed=" + old.Failed + " loaded=" + old.Loaded + " warnings=" + noInterface);

        // ---- C9: errors of authorities the option does not cover are logged boundedly ----
        // The page decides how many requests it makes and how long their URLs are;
        // the log line is one per authority, short, and at most 16 of them.
        CertServer s9 = server("probe-c9");
        var extra = new List<CertServer>();
        for (int i = 0; i < 20; i++)
            extra.Add(server("probe-c9-" + i));
        Program.ClearLog();
        CertRun c9 = keep(startCertOverlay("CertUncoveredLog", pinned(s9, CertServer.Fingerprint(s9.Certificate)), s9.Url));
        waitReport(c9, 20000);
        string longPath = new string('a', 3000);
        var urls = new StringBuilder("[");
        foreach (CertServer e in extra)
            urls.Append("'" + e.Url + longPath + "?1','" + e.Url + longPath + "?2',");
        urls.Append("]");
        c9.Overlay.ExecuteScript(urls + ".forEach(function (u) { fetch(u, { mode: 'no-cors' }).catch(function () {}); });");
        Thread.Sleep(8000);
        List<string> uncovered = CollectedLog().Where(l => l.Contains("not covered by AcceptCertificates")).ToList();
        check("C9 certificate errors of authorities the option does not cover (20 servers, two requests each, 3000-character URLs): one short line per authority, 16 lines at most with a last line saying the rest is not logged, no page-supplied URL text in the log",
            c9.Loaded && uncovered.Count == 16 && uncovered.All(l => l.Length < 300)
            && uncovered.Select(l => l).Distinct().Count() == uncovered.Count
            && uncovered[uncovered.Count - 1].Contains("Further ones are not logged"),
            "lines=" + uncovered.Count + " longest=" + (uncovered.Count == 0 ? 0 : uncovered.Max(l => l.Length)));

        // ---- M: what the browser remembers ----
        // M1/M5: a certificate accepted once is cached by the browser for the host. Server sM
        // is accepted by overlay P (pinned). Then, in the same browser:
        CertServer sM = server("probe-memory");
        Program.ClearLog();
        CertRun p = keep(startCertOverlay("CertMemoryP", pinned(sM, CertServer.Fingerprint(sM.Certificate)), sM.Url));
        waitReport(p, 20000);
        check("M0 overlay P accepts server M's certificate (pinned), so the browser has been told ALWAYS_ALLOW for it",
            pageWorks(p), "report=" + p.Report);

        // Q: another overlay of the same environment, no option at all.
        CertRun q = keep(startCertOverlay("CertMemoryQ", new OverlayOptions(), sM.Url));
        waitReport(q, 15000);
        bool qLoads = q.Loaded && q.Field("fetch") == "42";
        Console.WriteLine("(measured) M1 a second overlay of the same browser, no option, same server: loads=" + qLoads + " report=" + q.Report);

        // R: another overlay with a WRONG pin for the same server.
        CertRun r2 = keep(startCertOverlay("CertMemoryWrongPin", pinned(sM, CertServer.Fingerprint(sOther.Certificate)), sM.Url));
        waitReport(r2, 15000);
        bool wrongPinLoads = r2.Loaded && r2.Field("fetch") == "42";
        Console.WriteLine("(measured) M2 an overlay with a wrong pin for the same server: loads=" + wrongPinLoads + " refusal logged=" + Program.WarningContains("refused the certificate of " + sM.Authority));

        // After P is gone.
        p.Overlay.Dispose();
        Thread.Sleep(500);
        CertRun afterGone = keep(startCertOverlay("CertMemoryAfter", new OverlayOptions(), sM.Url));
        waitReport(afterGone, 15000);
        bool afterLoads = afterGone.Loaded && afterGone.Field("fetch") == "42";
        Console.WriteLine("(measured) M3 after the accepting overlay was disposed, a new overlay, no option: loads=" + afterLoads);

        // Same host, same certificate, another port, in the browser that accepted it (before any
        // HUD exists, so this windowed overlay is in the main browser too).
        // Needs a server that presents sM's certificate on a different port.
        CertServer sTwin = new CertServer(new X509Certificate2(sM.Certificate));
        servers.Add(sTwin);
        CertRun twin = keep(startCertOverlay("CertMemoryTwin", new OverlayOptions(), sTwin.Url));
        waitReport(twin, 15000);
        bool twinLoads = twin.Loaded && twin.Field("fetch") == "42";
        Console.WriteLine("(measured) M6 the same certificate on another port of the same host, no option: loads=" + twinLoads);

        // Another browser: a transparent overlay up makes the next windowed one start a second browser.
        // Every windowed overlay is closed first, so the main browser hosts only the HUD.
        foreach (CertRun earlier in runs)
            earlier.Overlay.Dispose();
        runs.Clear();
        Thread.Sleep(800);
        CertRun hud = keep(startCertOverlay("CertMemoryHud", new OverlayOptions { Transparent = true }, null));
        hud.Overlay.LoadHtml("<p style='color:white'>hud</p>");
        wait(() => hud.Loaded || hud.Failed, 25000);
        CertRun inSpare = keep(startCertOverlay("CertMemorySpare", new OverlayOptions(), sM.Url));
        waitReport(inSpare, 25000);
        Type host = typeof(WebOverlays).Assembly.GetType("WebOverlay.OverlayHost");
        IntPtr spare = (IntPtr)host.GetField("spareEnvironment", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
        bool spareLoads = inSpare.Loaded && inSpare.Field("fetch") == "42";
        Console.WriteLine("(measured) M4 the second browser (spare environment present=" + (spare != IntPtr.Zero) + "), no option: loads=" + spareLoads + " report=" + inSpare.Report);
        // And the same fresh server in the second browser must be refused to be sure the second browser works at all.
        CertServer sFresh = server("probe-memory-fresh");
        CertRun spareFresh = keep(startCertOverlay("CertMemorySpareFresh", new OverlayOptions(), sFresh.Url));
        wait(() => spareFresh.Loaded || Program.WarningContains("the page did not load"), 15000);
        Thread.Sleep(1500);
        bool freshRefused = !spareFresh.Loaded && sFresh.RequestCount == 0;
        Console.WriteLine("(measured) M5 control: a never-accepted server in the same second browser, no option: refused=" + freshRefused);

        // Findings, asserted so a runtime that changes them is noticed.
        check("M1 the browser's memory is shared: once one overlay has had a certificate accepted, a second overlay of the same browser loads the same server WITHOUT the option",
            qLoads, "loads=" + qLoads);
        check("M2 ... and a wrong pin in another overlay does not stop it: the event is not raised again, so the pin is never consulted",
            wrongPinLoads && !Program.WarningContains("refused the certificate of " + sM.Authority), "loads=" + wrongPinLoads);
        check("M3 ... and the memory outlives the overlay that caused it",
            afterLoads, "loads=" + afterLoads);
        check("M4 ... the second browser (own user-data folder) has its own session: the same server is refused there",
            spare != IntPtr.Zero && !spareLoads, "spare=" + (spare != IntPtr.Zero) + " loads=" + spareLoads);
        check("M5 control for M4: a server nobody ever accepted is refused in that second browser as well (so M4's refusal is the browser, not the server)",
            spare != IntPtr.Zero && freshRefused, "refused=" + freshRefused);
        check("M6 the memory is per host and certificate, not per port: the same certificate on another port of 127.0.0.1 loads without the option",
            twinLoads, "loads=" + twinLoads);

        foreach (CertRun run in runs)
            run.Overlay.Dispose();
        foreach (CertServer s in servers)
            s.Dispose();
        Thread.Sleep(300);
        setDiagnose(false);
        finish();
    }

    // The probe's own log capture is private to Program; these read it back.
    private static List<string> CollectedLog() => Program.AllLog();

    private static List<string> CollectedWarnings() => Program.AllWarnings();

    private static string LogLine(string fragment) =>
        Program.AllWarnings().Concat(Program.AllLog()).FirstOrDefault(l => l.Contains(fragment));
}
