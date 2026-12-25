using System;
using System.Text;

namespace WebOverlay
{
    /// <summary>
    /// The framing behind named channels and request/reply.
    ///
    /// Every consumer of this library independently invented "prefix:payload"
    /// and hand-wrote the page half of it, which is why this exists. What it
    /// deliberately does not do is take over the plain string API: a message
    /// that is not a well-formed envelope reaches
    /// <see cref="IWebOverlay.MessageReceived"/> exactly as it was sent, so
    /// hand-written pages and older consumers keep working untouched.
    ///
    /// The envelope is JSON with a reserved marker, `__wo`, plus a kind
    /// ("m" message, "q" request, "a" answer), the channel, the payload and -
    /// for a request and its answer - an id. A page must not send JSON with a
    /// top-level `__wo` of its own; that name is the reservation.
    /// </summary>
    internal static class ChannelProtocol
    {
        public const int Version = 1;

        /// <summary>
        /// Channels under this prefix are the library talking to its own shim,
        /// and never reach a consumer.
        /// </summary>
        public const string ReservedPrefix = "__wo.";

        /// <summary>The rectangles an overlay is cut down to; see the shim.</summary>
        public const string ShapeChannel = ReservedPrefix + "shape";

        /// <summary>
        /// Problems the page itself reports. Nothing inside a document reaches
        /// the game log otherwise: a refused font, a script that threw, a
        /// promise nobody caught - the page renders, looks wrong, and says so
        /// only in a developer console nobody has open on a player's machine.
        /// </summary>
        public const string DiagChannel = ReservedPrefix + "diag";

        /// <summary>
        /// The page asking to move or resize its own window, from a pointer
        /// press it is handling - the way a frameless overlay gets a title
        /// bar and a resize corner without the mod relaying every mouse
        /// movement. The payload is "move" or the edge being dragged.
        /// </summary>
        public const string DragChannel = ReservedPrefix + "drag";

        public const string KindMessage = "m";
        public const string KindRequest = "q";
        public const string KindAnswer = "a";

        /// <summary>
        /// The shim for one overlay: the constant below with its environment
        /// filled in. What the page is told is what the overlay actually got,
        /// decided before any of this is injected.
        /// </summary>
        public static string ShimFor(OverlayTransparency transparency, bool injectTheme, bool diagnostics)
        {
            string mode = transparency == OverlayTransparency.Composition ? "composition"
                : transparency == OverlayTransparency.ChromaKey ? "chroma"
                : "none";
            return Shim
                .Replace("/*!WO_THEME!*/", injectTheme ? ThemeTokens : "")
                .Replace("/*!WO_DIAG!*/", diagnostics ? PageDiagnostics : "")
                .Replace("/*!WO_ENV!*/",
                "{ transparency: '" + mode + "', theme: " + (injectTheme ? "true" : "false") + " }");
        }

        /// <summary>
        /// Only injected while the consumer asked for it, so a page pays
        /// nothing for this the rest of the time. It reports and never
        /// swallows: the original console function is still called, and
        /// onerror returns nothing, so a page's own handling is untouched.
        /// </summary>
        private const string PageDiagnostics = @"
    // Every hook below builds its text INSIDE this try. A reason or an
    // argument whose toString throws - a Symbol, an exotic object - would
    // otherwise throw in the hook itself, and a diagnostic that breaks the
    // page it is watching is worse than none.
    function diag(build) {
      try {
        var what = typeof build === 'function' ? build() : build;
        send({ __wo: 1, t: 'm', c: '__wo.diag', p: String(what).slice(0, 400) });
      } catch (e) { }
    }
    window.addEventListener('error', function (e) {
      diag(function () { return 'error: ' + (e && e.message) + ' @ ' + (e && e.filename) + ':' + (e && e.lineno); });
    });
    window.addEventListener('unhandledrejection', function (e) {
      diag(function () { return 'unhandled rejection: ' + (e && e.reason); });
    });
    ['error', 'warn'].forEach(function (level) {
      var original = console[level];
      console[level] = function () {
        // The page's own console first and unconditionally: whatever happens
        // in here, what the page asked for has already happened.
        var passed = original.apply(console, arguments);
        var args = arguments;
        diag(function () { return level + ': ' + Array.prototype.join.call(args, ' '); });
        return passed;
      };
    });
    // The case this was written for: a face refused by a cross-origin check
    // renders as a silent fallback, and nothing anywhere says so.
    if (document.fonts && document.fonts.ready) {
      document.fonts.ready.then(function () {
        var failed = [];
        document.fonts.forEach(function (f) { if (f.status === 'error') failed.push(f.family); });
        if (failed.length) diag('fonts failed to load: ' + failed.join(', '));
      });
    }";

        /// <summary>The library palette, applied only when a mod asks for it.</summary>
        private const string ThemeTokens = @"
      root.style.setProperty('--wo-gold', '#c2ad6d');
      root.style.setProperty('--wo-ink', 'rgba(16,17,13,0.74)');
      root.style.setProperty('--wo-text', '#d0cdbd');
      root.style.setProperty('--wo-dim', '#918e7e');
      root.style.setProperty('--wo-accent', '#72ba80');
      root.style.setProperty('--wo-border', 'rgba(194,173,109,0.35)');
      root.style.setProperty('--wo-radius', '8px');
      root.style.setProperty('--wo-font', ""'Segoe UI',system-ui,sans-serif"");";

        /// <summary>
        /// Runs before any page script, on every document, so `window.overlay`
        /// is there by the time a page wants it. It only wraps the existing
        /// message bridge - it grants a page nothing the bridge did not
        /// already give it, and the source filter still decides who may talk.
        /// Injected through <see cref="ShimFor"/>, never raw.
        /// </summary>
        public const string Shim = @"(function () {
  if (!window.chrome || !window.chrome.webview || window.overlay) return;
  var handlers = Object.create(null), responders = Object.create(null), pending = {}, next = 1;
  var env = /*!WO_ENV!*/;
  function send(o) { window.chrome.webview.postMessage(JSON.stringify(o)); }
  // A move or resize handed to the library. The page never sees the
  // button come up - the library holds the mouse until then - so the
  // answer is the end of the gesture: 'moved', 'unchanged' or 'refused'.
  // No deadline: a drag lasts as long as the player holds the button,
  // and the library answers every one.
  function gesture(what) {
    return new Promise(function (resolve) {
      var id = next++;
      pending[id] = resolve;
      send({ __wo: 1, t: 'q', c: '__wo.drag', p: what, i: id });
    });
  }
  // A page's own error, raised again where the page's own tooling looks:
  // thrown from a timer it is an ordinary uncaught error, so DevTools,
  // window.onerror and the page diagnostics all see it - and what is being
  // delivered carries on, because nothing is thrown through it. The timer
  // is taken now, so a page that replaces setTimeout cannot hide a report.
  var later = window.setTimeout;
  function report(x) {
    try { later.call(window, function () { throw x; }, 0); } catch (e) { }
  }
  // What a payload becomes on the wire, which is always text. Strings, numbers
  // and booleans are their own text; null and undefined are null. Arrays and
  // plain objects (the prototype is Object.prototype or null - or, from
  // another frame, an object whose prototype has none) are JSON, which is what
  // a page handing over an object means. Anything else - a Date, a Map, a
  // class instance - keeps String(v): its own toString is the only reading of
  // it that is not a guess. JSON.stringify throws on a cycle or a BigInt and
  // may return nothing; neither may stop the send, so that falls back to
  // String(v) - or the Object.prototype tag where even that throws - and the
  // error is reported. It never throws itself.
  function text(v) {
    if (v === null || v === undefined) return null;
    try {
      if (typeof v === 'object') {
        var proto = Object.getPrototypeOf(v);
        if (Array.isArray(v) || proto === null || proto === Object.prototype
            || Object.getPrototypeOf(proto) === null) {
          try {
            var json = JSON.stringify(v);
            if (typeof json === 'string') return json;
          } catch (x) { report(x); }
        }
      }
      try { return String(v); } catch (x) {
        // An object without a toString (a null-prototype one) has no reading
        // of its own; the tag is what String(v) gives every other plain object.
        report(x);
        return Object.prototype.toString.call(v);
      }
    } catch (x) { report(x); return null; }
  }
  // The page learns what it is running in without asking the mod: a class on
  // the root element, and the palette when the mod asked for it. The document
  // element may not exist yet at this point, hence the retry.
  function describe() {
    var root = document.documentElement;
    if (!root) return false;
    root.classList.add(env.transparency === 'composition' ? 'wo-composed'
      : env.transparency === 'chroma' ? 'wo-chroma' : 'wo-opaque');
    if (env.theme) {/*!WO_THEME!*/}
    return true;
  }
  if (!describe()) {
    document.addEventListener('readystatechange', describe);
    document.addEventListener('DOMContentLoaded', describe);
  }
/*!WO_DIAG!*/
  window.overlay = {
    env: env,
    on: function (channel, fn, options) {
      var handler = fn;
      if (options && options.latest) {
        // Only the newest payload is worth rendering: keep it, and hand it
        // over once per frame instead of running behind.
        var pending = null, scheduled = false;
        handler = function (p) {
          pending = p;
          if (scheduled) return;
          scheduled = true;
          var deliver = function () {
            scheduled = false;
            var value = pending;
            pending = null;
            try { fn(value); } catch (x) { report(x); }
          };
          if (window.requestAnimationFrame) window.requestAnimationFrame(deliver);
          else setTimeout(deliver, 16);
        };
        handler.inner = fn;
      }
      (handlers[channel] = handlers[channel] || []).push(handler);
    },
    off: function (channel, fn) {
      var list = handlers[channel];
      if (!list) return;
      for (var i = 0; i < list.length; i++) {
        if (list[i] !== fn && list[i].inner !== fn) continue;
        list.splice(i, 1);
        return;
      }
    },
    send: function (channel, payload) {
      send({ __wo: 1, t: 'm', c: String(channel), p: text(payload) });
    },
    onRequest: function (channel, fn) { responders[channel] = fn; },
    setShape: function (items) {
      var scale = window.devicePixelRatio || 1, parts = [];
      for (var i = 0; i < (items || []).length; i++) {
        var r = items[i], box;
        if (r && typeof r.getBoundingClientRect === 'function') box = r.getBoundingClientRect();
        else if (r) box = { left: r.x, top: r.y, width: r.w, height: r.h };
        else continue;
        parts.push([Math.floor(box.left * scale), Math.floor(box.top * scale),
                    Math.ceil(box.width * scale), Math.ceil(box.height * scale)].join(','));
      }
      send({ __wo: 1, t: 'm', c: '__wo.shape', p: parts.join(';') });
    },
    beginMove: function () { return gesture('move'); },
    beginResize: function (edge) { return gesture(String(edge)); },
    request: function (channel, payload, timeoutMs) {
      return new Promise(function (resolve) {
        var id = next++;
        pending[id] = resolve;
        send({ __wo: 1, t: 'q', c: String(channel), p: text(payload), i: id });
        setTimeout(function () {
          if (!pending[id]) return;
          delete pending[id];
          resolve(null);
        }, timeoutMs > 0 ? timeoutMs : 5000);
      });
    }
  };
  window.chrome.webview.addEventListener('message', function (e) {
    var m;
    try { m = JSON.parse(String(e.data)); } catch (x) { return; }
    if (!m || m.__wo !== 1) return;
    if (m.t === 'm') {
      // A copy: a handler that calls off() during delivery would otherwise
      // shift the list under the loop and its neighbour would be skipped.
      var list = (handlers[m.c] || []).slice();
      for (var i = 0; i < list.length; i++) {
        try { list[i](m.p); } catch (x) { report(x); }
      }
    } else if (m.t === 'q') {
      var fn = responders[m.c];
      Promise.resolve().then(function () { return fn ? fn(m.p) : null; }).then(
        function (v) { send({ __wo: 1, t: 'a', c: m.c, p: text(v), i: m.i }); },
        // The mod still gets its null, so nothing waits for a deadline; the
        // page also gets to hear that its responder failed.
        function (x) { report(x); send({ __wo: 1, t: 'a', c: m.c, p: null, i: m.i }); });
    } else if (m.t === 'a') {
      var resolve = pending[m.i];
      if (resolve) { delete pending[m.i]; resolve(m.p); }
    }
  });
})();";

        public static string Message(string channel, string payload) =>
            build(KindMessage, channel, payload, 0);

        public static string Request(string channel, string payload, int id) =>
            build(KindRequest, channel, payload, id);

        public static string Answer(string channel, string payload, int id) =>
            build(KindAnswer, channel, payload, id);

        private static string build(string kind, string channel, string payload, int id)
        {
            var text = new StringBuilder(64);
            text.Append("{\"__wo\":").Append(Version)
                .Append(",\"t\":\"").Append(kind)
                .Append("\",\"c\":");
            appendString(text, channel);
            text.Append(",\"p\":");
            appendString(text, payload);
            if (id != 0)
                text.Append(",\"i\":").Append(id);
            return text.Append('}').ToString();
        }

        private static void appendString(StringBuilder text, string value)
        {
            if (value == null)
            {
                text.Append("null");
                return;
            }
            text.Append('"');
            foreach (char c in value)
            {
                switch (c)
                {
                    case '"': text.Append("\\\""); break;
                    case '\\': text.Append("\\\\"); break;
                    case '\b': text.Append("\\b"); break;
                    case '\f': text.Append("\\f"); break;
                    case '\n': text.Append("\\n"); break;
                    case '\r': text.Append("\\r"); break;
                    case '\t': text.Append("\\t"); break;
                    default:
                        // Control characters and the line separators JSON
                        // parsers disagree about; everything else goes through
                        // as itself, so payloads stay readable in the log.
                        if (c < 0x20 || c == (char)0x2028 || c == (char)0x2029)
                            text.Append("\\u").Append(((int)c).ToString("x4"));
                        else
                            text.Append(c);
                        break;
                }
            }
            text.Append('"');
        }

        /// <summary>
        /// Recognises an envelope, and nothing else. Anything the least bit
        /// off - a nested object, a missing marker, a stray token - is not an
        /// envelope, and the caller passes the message on untouched rather
        /// than guessing. Only the fields this protocol defines exist, so a
        /// full JSON reader would be more than is needed here and more to get
        /// wrong.
        /// </summary>
        public static bool TryParse(string text, out string kind, out string channel, out string payload, out int id)
        {
            kind = null;
            channel = null;
            payload = null;
            id = 0;
            if (text == null || text.Length < 2 || text[0] != '{' || text[text.Length - 1] != '}')
                return false;
            if (text.IndexOf("\"__wo\"", StringComparison.Ordinal) < 0)
                return false;

            bool marked = false;
            int at = 1;
            skipSpace(text, ref at);
            if (at < text.Length && text[at] == '}')
                return false;

            while (at < text.Length)
            {
                skipSpace(text, ref at);
                if (!tryReadString(text, ref at, out string name))
                    return false;
                skipSpace(text, ref at);
                if (at >= text.Length || text[at] != ':')
                    return false;
                at++;
                skipSpace(text, ref at);
                if (at >= text.Length)
                    return false;

                switch (name)
                {
                    case "__wo":
                        if (!tryReadInt(text, ref at, out int version) || version != Version)
                            return false;
                        marked = true;
                        break;
                    case "t":
                        if (!tryReadString(text, ref at, out kind))
                            return false;
                        break;
                    case "c":
                        if (!tryReadString(text, ref at, out channel))
                            return false;
                        break;
                    case "p":
                        if (isNull(text, ref at))
                            payload = null;
                        else if (!tryReadString(text, ref at, out payload))
                            return false;
                        break;
                    case "i":
                        if (!tryReadInt(text, ref at, out id))
                            return false;
                        break;
                    default:
                        return false;
                }

                skipSpace(text, ref at);
                if (at < text.Length && text[at] == ',')
                {
                    at++;
                    continue;
                }
                if (at == text.Length - 1 && text[at] == '}')
                    break;
                return false;
            }

            return marked
                && (kind == KindMessage || kind == KindRequest || kind == KindAnswer)
                && channel != null
                && (kind == KindMessage || id != 0);
        }

        private static void skipSpace(string text, ref int at)
        {
            while (at < text.Length && (text[at] == ' ' || text[at] == '\t' || text[at] == '\n' || text[at] == '\r'))
                at++;
        }

        private static bool isNull(string text, ref int at)
        {
            if (string.CompareOrdinal(text, at, "null", 0, 4) != 0)
                return false;
            at += 4;
            return true;
        }

        private static bool tryReadInt(string text, ref int at, out int value)
        {
            value = 0;
            int start = at;
            while (at < text.Length && text[at] >= '0' && text[at] <= '9')
                at++;
            return at > start
                && at - start < 10
                && int.TryParse(text.Substring(start, at - start), out value);
        }

        private static bool tryReadString(string text, ref int at, out string value)
        {
            value = null;
            if (at >= text.Length || text[at] != '"')
                return false;
            at++;
            var result = new StringBuilder(16);
            while (at < text.Length)
            {
                char c = text[at++];
                if (c == '"')
                {
                    value = result.ToString();
                    return true;
                }
                if (c != '\\')
                {
                    result.Append(c);
                    continue;
                }
                if (at >= text.Length)
                    return false;
                char escaped = text[at++];
                switch (escaped)
                {
                    case '"': result.Append('"'); break;
                    case '\\': result.Append('\\'); break;
                    case '/': result.Append('/'); break;
                    case 'b': result.Append('\b'); break;
                    case 'f': result.Append('\f'); break;
                    case 'n': result.Append('\n'); break;
                    case 'r': result.Append('\r'); break;
                    case 't': result.Append('\t'); break;
                    case 'u':
                        if (at + 4 > text.Length
                            || !int.TryParse(text.Substring(at, 4),
                                System.Globalization.NumberStyles.HexNumber,
                                System.Globalization.CultureInfo.InvariantCulture, out int code))
                            return false;
                        result.Append((char)code);
                        at += 4;
                        break;
                    default:
                        return false;
                }
            }
            return false;
        }
    }
}
