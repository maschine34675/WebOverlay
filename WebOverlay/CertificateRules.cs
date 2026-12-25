using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace WebOverlay
{
    /// <summary>
    /// What an overlay may accept of a server whose certificate the browser
    /// cannot verify: the parsed form of
    /// <see cref="OverlayOptions.AcceptCertificates"/> and the one decision
    /// made from it. Kept apart from the window so the rules - the part a
    /// mistake would turn into a hole - read in one place and touch no COM.
    /// </summary>
    internal sealed class CertificateRules
    {
        private sealed class Rule
        {
            public string Authority;
            public byte[] Pin; // null: any certificate for this authority
        }

        private readonly List<Rule> rules = new List<Rule>();

        /// <summary>Authorities written without a pin, for the one warning.</summary>
        public readonly List<string> Unpinned = new List<string>();

        public int Count => rules.Count;

        /// <summary>
        /// Parses the mod's entries. False with the sentence to log when one
        /// cannot be acted on: nothing is skipped and nothing is loosened,
        /// since a pin read as "no pin" would be the weaker reading of what
        /// the mod wrote.
        /// </summary>
        /// <param name="entries">The mod's option, as given.</param>
        /// <param name="allowedOrigins">
        /// The origins of <see cref="OverlayOptions.AllowedOrigins"/>, already
        /// normalised by the caller the way the navigation filter spells them.
        /// </param>
        /// <param name="result">The parsed rules; empty when nothing was asked.</param>
        /// <param name="error">The sentence to log when this returns false.</param>
        public static bool TryParse(AcceptedCertificate[] entries, ICollection<string> allowedOrigins,
            out CertificateRules result, out string error)
        {
            result = new CertificateRules();
            error = null;
            if (entries == null)
                return true;
            for (int i = 0; i < entries.Length; i++)
            {
                string label = "AcceptCertificates entry " + (i + 1);
                AcceptedCertificate entry = entries[i];
                if (entry == null)
                {
                    error = label + " is null.";
                    return false;
                }
                if (!TryParseAuthority(entry.Authority, out string key, out string origin, out string why))
                {
                    // Without the entry itself: what failed to parse can be
                    // a whole address with a password or a token in it, and
                    // this text goes into FailureMessage and the log.
                    error = label + ": " + why;
                    return false;
                }
                if (!allowedOrigins.Contains(origin))
                {
                    error = label + " (" + entry.Authority + "): " + origin
                        + " is not in AllowedOrigins, so the overlay could never navigate there; list it there too.";
                    return false;
                }
                byte[] pin = null;
                if (entry.Sha256 != null)
                {
                    if (!TryParsePin(entry.Sha256, out pin))
                    {
                        error = label + " (" + entry.Authority
                            + "): the pin is not a SHA-256 fingerprint (64 hexadecimal digits, optionally with ':' or spaces between the bytes).";
                        return false;
                    }
                }
                else if (!result.Unpinned.Contains(entry.Authority.Trim()))
                {
                    result.Unpinned.Add(entry.Authority.Trim());
                }
                result.rules.Add(new Rule { Authority = key, Pin = pin });
            }
            return true;
        }

        /// <summary>
        /// `host:port` only. The port is required so that "the default port"
        /// is a decision the mod makes in writing, not one the library makes
        /// for it. Returns the key the request side compares and the origin
        /// the navigation filter knows the authority by.
        /// </summary>
        internal static bool TryParseAuthority(string text, out string key, out string origin, out string why)
        {
            key = origin = null;
            why = "not a `host:port` authority";
            if (string.IsNullOrWhiteSpace(text))
                return false;
            text = text.Trim();
            foreach (char c in text)
            {
                if (char.IsWhiteSpace(c) || c == '/' || c == '\\' || c == '@' || c == '?' || c == '#' || c == '*')
                {
                    why = "not a `host:port` authority (no scheme, user info, path or wildcard)";
                    return false;
                }
            }
            int colon = text.LastIndexOf(':');
            if (colon <= 0 || colon == text.Length - 1)
            {
                why = "the port is missing; write it out, even 443";
                return false;
            }
            string portText = text.Substring(colon + 1);
            if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int port)
                || port < 1 || port > 65535)
            {
                why = "the port is not a number from 1 to 65535";
                return false;
            }
            string host = text.Substring(0, colon);
            // An unbracketed colon in the host is an IPv6 literal without its
            // brackets, which would also swallow the port.
            if (host.IndexOf(':') >= 0 && !(host.StartsWith("[", StringComparison.Ordinal)
                && host.EndsWith("]", StringComparison.Ordinal)))
                return false;
            if (!Uri.TryCreate("https://" + host + ":" + port.ToString(CultureInfo.InvariantCulture),
                    UriKind.Absolute, out Uri parsed)
                || string.IsNullOrEmpty(parsed.Host) || parsed.AbsolutePath != "/")
            {
                why = "the host is not valid";
                return false;
            }
            key = KeyOf(parsed);
            origin = HostSpelling.Origin(parsed);
            return true;
        }

        // An IPv6 literal keeps its brackets: IdnHost drops them, and
        // "::1" + ":6969" would read as a longer address. Both sides of the
        // comparison come through here, so this is about being unambiguous.
        private static string KeyOf(Uri uri)
        {
            return HostSpelling.Of(uri) + ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// The authority key of a request URI, or null for anything that is
        /// not an https request - an http page on the same port is plain text
        /// and has no certificate to accept.
        /// </summary>
        public static string KeyOfRequest(string uri)
        {
            if (uri == null || !Uri.TryCreate(uri, UriKind.Absolute, out Uri parsed)
                || parsed.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(parsed.Host))
                return null;
            return KeyOf(parsed);
        }

        /// <summary>Whether any entry names this authority at all.</summary>
        public bool Covers(string key) => rules.Exists(r => r.Authority == key);

        /// <summary>
        /// Whether the certificate may be accepted for the authority. The
        /// DER bytes are asked for only when a pinned entry needs them.
        /// </summary>
        public bool Accepts(string key, Func<byte[]> certificateDer, out string fingerprint)
        {
            fingerprint = null;
            bool pinned = false;
            foreach (Rule rule in rules)
            {
                if (rule.Authority != key)
                    continue;
                if (rule.Pin == null)
                    return true;
                pinned = true;
            }
            if (!pinned)
                return false;
            byte[] der = certificateDer();
            if (der == null || der.Length == 0)
                return false;
            byte[] hash;
            using (SHA256 sha = SHA256.Create())
                hash = sha.ComputeHash(der);
            fingerprint = Hex(hash);
            foreach (Rule rule in rules)
            {
                if (rule.Authority == key && rule.Pin != null && Same(rule.Pin, hash))
                    return true;
            }
            return false;
        }

        internal static bool TryParsePin(string text, out byte[] pin)
        {
            pin = null;
            var digits = new StringBuilder(64);
            foreach (char c in text)
            {
                if (c == ':' || c == ' ')
                    continue;
                if (!Uri.IsHexDigit(c))
                    return false;
                digits.Append(c);
            }
            if (digits.Length != 64)
                return false;
            pin = new byte[32];
            for (int i = 0; i < 32; i++)
                pin[i] = byte.Parse(digits.ToString(2 * i, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            return true;
        }

        /// <summary>
        /// The DER bytes inside a PEM block, or null. The browser hands the
        /// certificate over only as PEM text (ToPemEncoding); the fingerprint
        /// people quote is over the bytes under the base64.
        /// </summary>
        internal static byte[] DerFromPem(string pem)
        {
            if (string.IsNullOrEmpty(pem))
                return null;
            var body = new StringBuilder();
            bool inside = false;
            foreach (string raw in pem.Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("-----BEGIN", StringComparison.Ordinal))
                {
                    inside = true;
                    continue;
                }
                if (line.StartsWith("-----END", StringComparison.Ordinal))
                    break;
                if (inside)
                    body.Append(line);
            }
            try
            {
                return body.Length == 0 ? null : Convert.FromBase64String(body.ToString());
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private static string Hex(byte[] bytes)
        {
            var text = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes)
                text.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return text.ToString();
        }

        private static bool Same(byte[] a, byte[] b)
        {
            if (a.Length != b.Length)
                return false;
            int difference = 0;
            for (int i = 0; i < a.Length; i++)
                difference |= a[i] ^ b[i];
            return difference == 0;
        }
    }

    /// <summary>
    /// How a host is written in `window.origin`, the same on every runtime.
    /// Uri.Host is not: .NET Framework 4.8 gives the expanded form of an
    /// IPv6 literal ("[0000:0000:0000:0000:0000:0000:0000:0001]" for [::1]),
    /// .NET 9 the short one, and the game's Mono is unmeasured. The browser
    /// serialises per the URL Standard, so the literal is parsed here and
    /// written out the same way instead of trusting the runtime's spelling.
    /// </summary>
    internal static class HostSpelling
    {
        /// <summary>
        /// The host of a parsed URI as `window.origin` shows it: lower case,
        /// punycode for an internationalised name, an IPv6 literal in
        /// brackets without zone id.
        /// </summary>
        public static string Of(Uri uri)
        {
            if (uri.HostNameType == UriHostNameType.IPv6)
            {
                string text = Ipv6(uri.Host);
                if (text != null)
                    return text;
                // Not reachable for a literal the runtime accepted; kept
                // unambiguous (brackets, no zone) rather than throwing.
                string host = uri.Host.ToLowerInvariant();
                int zone = host.IndexOf('%');
                return zone >= 0 ? host.Substring(0, zone) + "]" : host;
            }
            return uri.IdnHost.ToLowerInvariant();
        }

        /// <summary>
        /// The origin of an http(s) URI, lower case, as the navigation filter
        /// keys it. Only an IPv6 host is respelled; everything else stays as
        /// the runtime's GetLeftPart gives it, so what was allowed before is
        /// allowed now.
        /// </summary>
        public static string Origin(Uri uri)
        {
            string origin = uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
            if (uri.HostNameType != UriHostNameType.IPv6)
                return origin;
            int open = origin.IndexOf('[');
            int close = origin.IndexOf(']');
            string host = Of(uri);
            return open < 0 || close < open || host == null ? origin
                : origin.Substring(0, open) + host + origin.Substring(close + 1);
        }

        /// <summary>
        /// An IPv6 address, with or without brackets and zone id, serialised
        /// as the URL Standard does: eight 16-bit pieces in lower-case hex
        /// without leading zeros, the first longest run of two or more zero
        /// pieces written as "::", never with embedded IPv4 notation.
        /// Null when the text is not an IPv6 address.
        /// </summary>
        public static string Ipv6(string text)
        {
            if (text == null)
                return null;
            text = text.Trim();
            if (text.Length > 1 && text[0] == '[' && text[text.Length - 1] == ']')
                text = text.Substring(1, text.Length - 2);
            int zone = text.IndexOf('%');
            if (zone >= 0)
                text = text.Substring(0, zone);
            if (text.IndexOf(':') < 0 || !System.Net.IPAddress.TryParse(text, out System.Net.IPAddress address)
                || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                return null;
            byte[] bytes = address.GetAddressBytes();
            if (bytes.Length != 16)
                return null;
            var pieces = new int[8];
            for (int i = 0; i < 8; i++)
                pieces[i] = (bytes[2 * i] << 8) | bytes[2 * i + 1];

            int bestStart = -1, bestLength = 0;
            for (int i = 0; i < 8;)
            {
                if (pieces[i] != 0) { i++; continue; }
                int start = i;
                while (i < 8 && pieces[i] == 0)
                    i++;
                if (i - start > bestLength)
                {
                    bestStart = start;
                    bestLength = i - start;
                }
            }
            if (bestLength < 2)
                bestStart = -1;

            var sb = new StringBuilder("[");
            for (int i = 0; i < 8; i++)
            {
                if (i == bestStart)
                {
                    sb.Append(i == 0 ? "::" : ":");
                    i += bestLength - 1;
                    continue;
                }
                sb.Append(pieces[i].ToString("x", CultureInfo.InvariantCulture));
                if (i < 7)
                    sb.Append(':');
            }
            return sb.Append(']').ToString();
        }
    }
}
