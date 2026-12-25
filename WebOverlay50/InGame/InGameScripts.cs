using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WebOverlay
{
    /// <summary>
    /// SPT 5.0 only. The script texts of the in-game engine. Pure text work:
    /// no Unity, no browser type, any thread. docs/INTERNALS.md explains why
    /// the page side is built this way.
    /// </summary>
    internal static class InGameScripts
    {
        /// <summary>
        /// The channel on which a document reports itself once the core
        /// script has run in it. Reserved, so it never reaches a consumer.
        /// </summary>
        internal const string HelloChannel = ChannelProtocol.ReservedPrefix + "hello";

        // The bridge the shim expects, on top of the browser's own window.vuplex (its post function and its
        // message event are measured, see docs/INTERNALS.md; its ready event, which was not recorded as
        // seen in the game, is listened for in case the object arrives late). "secret" is the wrapper's
        // variable: only the name appears here, so printing one of these functions does not give the
        // token away.
        //
        // The browser's object can appear after this script has run. Its post function is taken at first
        // sight, together with the built-ins needed later, so that a page replacing them afterwards is not
        // handed the token with its next message. The queue holds the texts without the token.
        //
        // A real EventTarget, as the window engine's object is one: a listener added twice is called once,
        // "once" works and a throwing listener is reported to the page without stopping the others.
        private const string Bridge = @"    if (!window.chrome) window.chrome = {};
    if (!window.chrome.webview) {
      var apply = Reflect.apply, Envelope = MessageEvent;
      var queue = [], outlet = null, post = null;
      var bridge = new EventTarget();
      var dispatch = bridge.dispatchEvent;
      var flush = function () {
        if (post === null) {
          var found = window.vuplex;
          if (!found || typeof found.postMessage !== 'function') return;
          outlet = found;
          post = found.postMessage;
        }
        while (queue.length > 0) {
          var next = queue.shift();
          try { apply(post, outlet, [secret + next]); } catch (x) { }
        }
      };
      bridge.postMessage = function (text) {
        if (typeof text !== 'string') return;
        queue.push(text);
        flush();
      };
      window.addEventListener('vuplexready', function () { flush(); });
      window.addEventListener('vuplexmessage', function (e) {
        apply(dispatch, bridge, [new Envelope('message', { data: e.data })]);
      });
      window.chrome.webview = bridge;
      flush();
    }
";

        // An expression that builds the runner. The core and the wrapper's fallback use this one text, so that
        // both answer alike. eval is called through a variable, which makes it indirect: var and function
        // declarations become globals and the script sees nothing of the runner. let, const and class end
        // with the script, unlike in a script the window engine runs.
        //
        // "C" makes the view run the script a second time, unwrapped, so it must not be said of a script
        // that ran. A policy that forbids eval throws an EvalError before any of the script runs; a script
        // may throw one of its own, which is why eval is then asked for something harmless. What stays
        // uncertain: a script that itself tightens the page's policy to forbid eval and then throws an
        // EvalError reads as refused.
        private const string Runner = @"(function () {
      var evaluate = window.eval, stringify = JSON.stringify, Refusal = EvalError;
      return function (source) {
        var json;
        try {
          json = stringify(evaluate(source));
        } catch (x) {
          var refused = false;
          try {
            if (x instanceof Refusal) {
              refused = true;
              evaluate('0');
              refused = false;
            }
          } catch (y) { }
          return refused ? 'C' : 'Jnull';
        }
        return 'J' + (typeof json === 'string' ? json : 'null');
      };
    })()";

        // The start of the browser's own answer to a script with a result when its wrapper around the script was
        // refused eval, as on a page without 'unsafe-eval'. The text was read in the browser's file; what
        // arrives in the game has not been measured.
        private const string BrowserRefusal = "ExecuteJavaScript() was unable to return";

        /// <summary>A new per-overlay token for <see cref="Bundle"/>: 32 hex digits from a cryptographic source.</summary>
        internal static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        /// <summary>
        /// The scripts to register for every new document, in order. Entry 0
        /// is the core; one more entry follows per usable user script.
        ///
        /// The core does nothing unless it runs in the top frame of a
        /// document the overlay may show: one whose address is a
        /// <c>data:</c> or <c>about:</c> one, or whose <c>window.origin</c>
        /// is in <paramref name="allowedOrigins"/> (origins as
        /// <c>scheme://host[:port]</c>, the form the window engine's origin
        /// helper gives). There it defines, each part in its own try/catch:
        /// the bridge (<c>window.chrome.webview</c> with <c>postMessage</c>
        /// for strings, <c>addEventListener</c> and
        /// <c>removeEventListener</c> for <c>message</c>, on top of the
        /// browser's own <c>window.vuplex</c>, queueing until that exists,
        /// every outgoing text prefixed with <paramref name="secret"/>, which
        /// lives in a closure and in no function a page could print); the
        /// library's unchanged shim from <see cref="ChannelProtocol.ShimFor"/>;
        /// the runner <c>window.__woRun</c> for <see cref="WrapForResult"/>;
        /// and the hello message, whose payload says which document it is (see
        /// <see cref="HelloIdentity"/>). A marker keeps a second registered
        /// copy of the core from running in the same document.
        ///
        /// User scripts follow the window engine's rules for limits, origins
        /// and frames; one without an origin list is passed on untouched.
        /// What is skipped is reported through <paramref name="warn"/>, one
        /// sentence each.
        /// </summary>
        internal static string[] Bundle(OverlayTransparency transparency, bool injectTheme, bool diagnostics,
            string secret, string[] allowedOrigins, UserScript[] userScripts, Action<string> warn)
        {
            var scripts = new List<string> { Core(transparency, injectTheme, diagnostics, secret, allowedOrigins) };
            addUserScripts(scripts, userScripts, warn);
            return scripts.ToArray();
        }

        /// <summary>The core alone, for registering again after the allowed origins grew.</summary>
        internal static string Core(OverlayTransparency transparency, bool injectTheme, bool diagnostics,
            string secret, string[] allowedOrigins)
        {
            var core = new StringBuilder(16 * 1024);
            core.Append("(function () {\n  var secret = ").Append(JsonString(secret)).Append(";\n")
                .Append("  var identity;\n");

            // Messages carry no sender in this browser, so a document that must not talk to the mod must not
            // get the bridge at all. A gate that cannot be evaluated counts as closed.
            core.Append("  try {\n")
                .Append("    if (window !== window.top) return;\n")
                .Append("    var scheme = window.location.protocol;\n")
                .Append("    identity = scheme === 'data:' || scheme === 'about:' ? 'inline' : window.origin;\n")
                .Append("    if (identity !== 'inline' && ")
                .Append(originList(allowedOrigins)).Append(".indexOf(identity) < 0) return;\n")
                .Append("  } catch (e) { return; }\n");

            // Behind the gate, so that an older copy with a shorter list does not mark a document that a newer
            // copy has to serve.
            core.Append("  try {\n")
                .Append("    if (Object.prototype.hasOwnProperty.call(window, '__woCore')) return;\n")
                .Append("    Object.defineProperty(window, '__woCore', { value: true });\n")
                .Append("  } catch (e) { return; }\n");

            appendPart(core, Bridge);
            appendPart(core, ChannelProtocol.ShimFor(transparency, injectTheme, diagnostics) + "\n");
            appendPart(core, "    Object.defineProperty(window, '__woRun', { value: " + Runner + " });\n");
            // The keys and their order are those of ChannelProtocol.Message. The payload is the identity as JSON
            // text.
            appendPart(core, "    window.chrome.webview.postMessage(JSON.stringify({ __wo: " + ChannelProtocol.Version
                + ", t: " + JsonString(ChannelProtocol.KindMessage) + ", c: " + JsonString(HelloChannel)
                + ", p: JSON.stringify(identity) }));\n");

            return core.Append("})();").ToString();
        }

        /// <summary>
        /// Reads the identity a hello carries: <c>inline</c> for a
        /// <c>data:</c> or <c>about:</c> document, otherwise the document's
        /// <c>window.origin</c>. <paramref name="payload"/> is the payload as
        /// <see cref="ChannelProtocol.TryParse"/> gives it. Null when it is
        /// not the JSON text of a string.
        /// </summary>
        internal static string HelloIdentity(string payload)
        {
            if (payload == null)
                return null;
            try
            {
                using JsonDocument document = JsonDocument.Parse(payload);
                JsonElement root = document.RootElement;
                return root.ValueKind == JsonValueKind.String ? root.GetString() : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>The DevTools message that switches the Page domain on.</summary>
        internal static string PageEnable(int id) =>
            "{\"id\":" + id.ToString(CultureInfo.InvariantCulture) + ",\"method\":\"Page.enable\"}";

        /// <summary>The DevTools message that tells the browser to refuse downloads.</summary>
        internal static string DenyDownloads(int id) =>
            "{\"id\":" + id.ToString(CultureInfo.InvariantCulture)
            + ",\"method\":\"Page.setDownloadBehavior\",\"params\":{\"behavior\":\"deny\"}}";

        /// <summary>
        /// What a page may not ask the player's system for, as the window
        /// engine refuses every permission request: each entry is the inside
        /// of a DevTools permission descriptor. Writing to the clipboard is
        /// left alone, as a window overlay's page may do that too.
        /// </summary>
        internal static readonly string[] DeniedPermissions =
        {
            "\"name\":\"geolocation\"",
            "\"name\":\"notifications\"",
            "\"name\":\"camera\"",
            "\"name\":\"microphone\"",
            "\"name\":\"clipboard-read\"",
            "\"name\":\"midi\",\"sysex\":true",
            "\"name\":\"midi\"",
            "\"name\":\"display-capture\"",
            "\"name\":\"accelerometer\"",
            "\"name\":\"gyroscope\"",
            "\"name\":\"magnetometer\"",
            "\"name\":\"ambient-light-sensor\"",
            "\"name\":\"idle-detection\"",
            "\"name\":\"local-fonts\"",
            "\"name\":\"window-management\"",
        };

        /// <summary>The DevTools message that tells the browser to answer requests for one permission with no.</summary>
        internal static string DenyPermission(int id, string descriptor) =>
            "{\"id\":" + id.ToString(CultureInfo.InvariantCulture)
            + ",\"method\":\"Browser.setPermission\",\"params\":{\"permission\":{" + descriptor
            + "},\"setting\":\"denied\"}}";

        /// <summary>The DevTools message that registers a script to run at the start of every new document.</summary>
        internal static string AddScriptOnNewDocument(int id, string source) =>
            "{\"id\":" + id.ToString(CultureInfo.InvariantCulture)
            + ",\"method\":\"Page.addScriptToEvaluateOnNewDocument\",\"params\":{\"source\":"
            + JsonString(source) + "}}";

        /// <summary>
        /// Wraps a consumer's script so that the browser's plain text result
        /// carries the script's completion value as JSON: it calls
        /// <c>window.__woRun</c> where the core defined it and an inline
        /// equivalent elsewhere, both with an indirect eval. See
        /// <see cref="TryReadResult"/>.
        /// </summary>
        internal static string WrapForResult(string script) =>
            "(window.__woRun || " + Runner + ")(" + JsonString(script) + ")";

        /// <summary>
        /// Reads what <see cref="WrapForResult"/> produced. True with
        /// <paramref name="json"/> set to the JSON text the window engine
        /// would give (<c>"null"</c> for undefined or a script that threw).
        /// False when the text is not the wrapper's, or when the page's
        /// policy kept the script from being evaluated, in which case
        /// <paramref name="evalRefused"/> is true: the wrapper says so, or
        /// the browser answers with its own explanation instead.
        /// </summary>
        internal static bool TryReadResult(string raw, out string json, out bool evalRefused)
        {
            json = null;
            evalRefused = raw == "C" || (raw != null && raw.StartsWith(BrowserRefusal, StringComparison.Ordinal));
            // JSON is never empty, so a lone "J" is not the wrapper's.
            if (raw == null || raw.Length < 2 || raw[0] != 'J')
                return false;
            json = raw.Substring(1);
            return true;
        }

        /// <summary>A text as a JSON string literal, quotes included, safe inside a script; null becomes <c>null</c>.</summary>
        internal static string JsonString(string text)
        {
            if (text == null)
                return "null";
            var result = new StringBuilder(text.Length + 16);
            result.Append('"');
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                switch (c)
                {
                    case '"': result.Append("\\\""); break;
                    case '\\': result.Append("\\\\"); break;
                    case '\b': result.Append("\\b"); break;
                    case '\f': result.Append("\\f"); break;
                    case '\n': result.Append("\\n"); break;
                    case '\r': result.Append("\\r"); break;
                    case '\t': result.Append("\\t"); break;
                    // "</" would end a surrounding script element.
                    case '/': result.Append(i > 0 && text[i - 1] == '<' ? "\\/" : "/"); break;
                    default:
                        // A surrogate without its partner would be replaced when the text is re-encoded on the
                        // way to the browser; escaped, it arrives as it was.
                        if (c < 0x20 || c == (char)0x2028 || c == (char)0x2029 || isLoneSurrogate(text, i))
                            result.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else
                            result.Append(c);
                        break;
                }
            }
            return result.Append('"').ToString();
        }

        private static bool isLoneSurrogate(string text, int at)
        {
            if (char.IsHighSurrogate(text[at]))
                return at + 1 >= text.Length || !char.IsLowSurrogate(text[at + 1]);
            if (char.IsLowSurrogate(text[at]))
                return at == 0 || !char.IsHighSurrogate(text[at - 1]);
            return false;
        }

        // A part that fails must not take the parts after it with it.
        private static void appendPart(StringBuilder core, string body) =>
            core.Append("  try {\n").Append(body).Append("  } catch (e) { }\n");

        // The list is re-spelled the way window.origin writes it (punycode, no user info). The opaque origin
        // "null" is left out: it would admit every sandboxed document of any site.
        private static string originList(string[] allowedOrigins)
        {
            var origins = new List<string>();
            foreach (string entry in allowedOrigins ?? Array.Empty<string>())
            {
                string origin = webOrigin(entry, out _);
                if (origin != null && !origins.Contains(origin))
                    origins.Add(origin);
            }
            return "[" + string.Join(",", origins.Select(JsonString)) + "]";
        }

        // scheme://host[:port] of an http or https address, null for anything else.
        private static string webOrigin(string text, out bool hasUserInfo)
        {
            hasUserInfo = false;
            if (text == null)
                return null;
            try
            {
                var parsed = new Uri(text, UriKind.Absolute);
                if ((parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
                    || string.IsNullOrEmpty(parsed.Host))
                    return null;
                hasUserInfo = !string.IsNullOrEmpty(parsed.UserInfo);
                return parsed.Scheme + "://" + HostSpelling.Of(parsed)
                    + (parsed.IsDefaultPort ? "" : ":" + parsed.Port.ToString(CultureInfo.InvariantCulture));
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Whether one of the user scripts that <see cref="Bundle"/> registers
        /// runs in documents of that origin: one without an origin list, or
        /// one whose list names it.
        /// </summary>
        internal static bool UserScriptRunsOn(UserScript[] userScripts, string origin)
        {
            var scopes = new List<string[]>();
            addUserScripts(new List<string>(), userScripts, null, scopes);
            foreach (string[] scope in scopes)
            {
                if (scope == null || Array.IndexOf(scope, origin) >= 0)
                    return true;
            }
            return false;
        }

        // The window engine's rules (OverlayWindow.prepareUserScripts), with its sentences. For every script
        // that is added, scopes (when given) gets its accepted origins, or null for a script without a list.
        private static void addUserScripts(List<string> scripts, UserScript[] requested, Action<string> warn,
            List<string[]> scopes = null)
        {
            if (requested == null)
                return;
            int used = 0;
            for (int i = 0; i < requested.Length; i++)
            {
                UserScript script = requested[i];
                string label = "user script " + (i + 1);
                if (script == null || string.IsNullOrWhiteSpace(script.Source))
                {
                    warn?.Invoke(label + " has no source and is skipped.");
                    continue;
                }
                if (used >= OverlayOptions.MaxUserScripts)
                {
                    warn?.Invoke(label + " is skipped: at most " + OverlayOptions.MaxUserScripts
                        + " user scripts are used.");
                    continue;
                }
                if (script.Source.Length > OverlayOptions.MaxUserScriptLength)
                {
                    warn?.Invoke(label + " is skipped: its source is " + script.Source.Length
                        + " characters, the limit is " + OverlayOptions.MaxUserScriptLength + ".");
                    continue;
                }
                string text = guardUserScript(script, label, warn, out string[] scope);
                if (text == null)
                    continue;
                scripts.Add(text);
                scopes?.Add(scope);
                used++;
            }
        }

        // As the window engine wraps it: a restriction is a check in front of the source, read from
        // window.origin, and a script without one is not touched. Null when the script must not run at all.
        private static string guardUserScript(UserScript script, string label, Action<string> warn,
            out string[] scope)
        {
            scope = null;
            var conditions = new List<string>();
            if (script.TopFrameOnly)
                conditions.Add("window === window.top");
            // An empty array is "no origin", not "any": a restriction a mod builds from a list must not widen
            // when the list is empty.
            if (script.Origins != null)
            {
                var accepted = new List<string>();
                for (int position = 0; position < script.Origins.Length; position++)
                {
                    string origin = userScriptOrigin(script.Origins[position]);
                    if (origin == null)
                    {
                        // By position and without the entry itself, as the window engine says it.
                        warn?.Invoke(label + ": the origin at position " + (position + 1)
                            + " is not scheme://host[:port] with http or https (or \"null\") and is ignored.");
                        continue;
                    }
                    if (!accepted.Contains(origin))
                        accepted.Add(origin);
                }
                if (accepted.Count == 0)
                {
                    warn?.Invoke(label + " is skipped: none of its origins is valid.");
                    return null;
                }
                scope = accepted.ToArray();
                conditions.Add("[" + string.Join(",", accepted.Select(JsonString)) + "].indexOf(window.origin) >= 0");
            }
            if (conditions.Count == 0)
                return script.Source;
            // The newline keeps a trailing line comment in the source from swallowing the closing brace.
            return "if (" + string.Join(" && ", conditions) + ") {\n" + script.Source + "\n}";
        }

        // Unlike the gate's list, a mod may name the opaque origin here, and an entry with user info is not
        // an origin.
        private static string userScriptOrigin(string entry)
        {
            if (entry != null && entry.Trim() == "null")
                return "null";
            string origin = webOrigin(entry, out bool hasUserInfo);
            return hasUserInfo ? null : origin;
        }
    }
}
