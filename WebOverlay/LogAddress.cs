using System;

namespace WebOverlay
{
    /// <summary>
    /// An address as a log line may carry it. Logs get passed around, and an
    /// address can hold a password, a token or a whole document, so what is
    /// printed is enough to tell which page is meant and no more.
    ///
    /// For printed text only. The original string is cut, not rebuilt, so the
    /// spelling stays the one the mod or the page wrote; comparisons, certificate
    /// keys and origin checks take the address as it is. Where a text can be read
    /// in two ways, the reading that prints less is taken.
    /// </summary>
    internal static class LogAddress
    {
        private const int Longest = 200;
        private const string Unreadable = "an unreadable address";

        private static readonly char[] Separators = { '/', '\\' };
        private static readonly string[] WebSchemes = { "http", "https", "ws", "wss", "ftp" };
        private static readonly string[] NamedWithoutSlashes =
        {
            "javascript", "mailto", "tel", "sms", "urn", "view-source", "filesystem",
            "http", "https", "ws", "wss", "ftp",
        };

        /// <summary>Null stays null, so a caller's own wording for "no address" still applies.</summary>
        public static string Of(string address)
        {
            if (address == null)
                return null;
            string text = address.Trim();
            // The browser drops tabs and line breaks from an address before it
            // reads it, and a line break has no place in a log line.
            if (text.IndexOfAny(new[] { '\t', '\r', '\n' }) >= 0)
                text = text.Replace("\t", "").Replace("\r", "").Replace("\n", "");
            if (startsWith(text, "data:"))
                return "a data: address";
            // about:blank and about:srcdoc#x say which document is meant and
            // carry nothing of anyone's.
            if (startsWith(text, "about:"))
                return cap(text);
            // A drive letter or a share is a file, however it was written.
            if (startsWith(text, "file:")
                || (text.Length > 1 && isSeparator(text[0]) && isSeparator(text[1]))
                || (text.Length > 2 && text[1] == ':' && isSeparator(text[2])))
                return cap("file:" + fileName(text));
            int colon = text.IndexOf(':');
            if (colon <= 0 || !isScheme(text, colon))
                return Unreadable;
            if (!Uri.TryCreate(text, UriKind.Absolute, out Uri _))
                return Unreadable;
            string scheme = text.Substring(0, colon);
            // A blob address is another address behind a prefix. One prefix
            // only: the address may be a page's, and nothing else bounds how
            // many of them it stacks.
            if (scheme.Equals("blob", StringComparison.OrdinalIgnoreCase))
            {
                string inner = text.Substring(colon + 1).Trim();
                return startsWith(inner, "blob:")
                    ? "a blob: address"
                    : cap(text.Substring(0, colon + 1) + Of(inner));
            }
            // Only for these schemes does the browser read '\' as '/'. For any
            // other, a '\' may stand inside a user name.
            bool backslashToo = isOneOf(scheme, WebSchemes);
            int start = colon + 1;
            while (start < text.Length && (text[start] == '/' || (backslashToo && text[start] == '\\')))
                start++;
            // Without "//" there is no host and path to keep apart from the
            // rest (javascript:, mailto:), so only the scheme is named. Only a
            // scheme known to be written that way: "name:secret@host" and
            // "computer:8080" have a user name or a computer in that place.
            if (start - colon - 1 < 2)
                return isOneOf(scheme, NamedWithoutSlashes) ? cap("a " + scheme + ": address") : Unreadable;
            int end = text.IndexOfAny(backslashToo ? new[] { '/', '\\', '?', '#' } : new[] { '/', '?', '#' }, start);
            if (end < 0)
                end = text.Length;
            // "domain\name:password@host": the browser ends the host at the
            // '\', the writer may have meant a user name. Not every runtime
            // lets such a text through to here; none gets it printed.
            if (end < text.Length && text[end] == '\\')
                return Unreadable;
            // User name and password stand before the last '@' of the authority.
            int at = end > start ? text.LastIndexOf('@', end - 1, end - start) : -1;
            // An '@' behind the authority is ordinary in a path or a query.
            // Not when the authority has user information of its own, and
            // not when it ends in a colon with no port: then a password may
            // hold the character that ended the authority, and the rest of
            // it would be printed as host or path.
            if (end > start && (at >= 0 || text[end - 1] == ':') && text.IndexOf('@', end) >= 0)
                return Unreadable;
            // A port is digits. Anything else behind the host's colon is the
            // start of a password, whatever the runtime made of it.
            int host = at < 0 ? start : at + 1;
            int bracket = end > host && text[host] == '[' ? text.LastIndexOf(']', end - 1, end - host) : -1;
            int port = bracket < 0 ? host : bracket + 1;
            int portColon = end > port ? text.LastIndexOf(':', end - 1, end - port) : -1;
            for (int i = portColon + 1; portColon >= 0 && i < end; i++)
            {
                if (text[i] < '0' || text[i] > '9')
                    return Unreadable;
            }
            string shown = at < 0 ? text : text.Remove(start, at + 1 - start);
            int cut = shown.IndexOfAny(new[] { '?', '#' });
            if (cut >= 0)
                shown = shown.Substring(0, cut) + (shown[cut] == '?' ? "?..." : "");
            return cap(shown);
        }

        private static bool startsWith(string text, string prefix) =>
            text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

        private static bool isSeparator(char c) => c == '/' || c == '\\';

        // A letter, then letters, digits, '+', '-' or '.'. Anything else before
        // the first colon is not a scheme, and the text is no address.
        private static bool isScheme(string text, int length)
        {
            for (int i = 0; i < length; i++)
            {
                char c = text[i];
                bool letter = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
                if (!letter && (i == 0 || !((c >= '0' && c <= '9') || c == '+' || c == '-' || c == '.')))
                    return false;
            }
            return length > 0;
        }

        private static bool isOneOf(string scheme, string[] known)
        {
            foreach (string one in known)
            {
                if (scheme.Equals(one, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // "%2F" and "%5C" in an address are separators, and so are they when
        // the percent sign itself is encoded, however often ("%25252F"). Each
        // becomes '/'; every other character stays as it was written.
        private static string decodeSeparators(string path)
        {
            if (path.IndexOf('%') < 0)
                return path;
            var result = new System.Text.StringBuilder(path.Length);
            int i = 0;
            while (i < path.Length)
            {
                if (path[i] == '%')
                {
                    int j = i + 1;
                    while (j + 3 < path.Length && path[j] == '2' && path[j + 1] == '5')
                        j += 2;
                    if (j + 1 < path.Length
                        && ((path[j] == '2' && (path[j + 1] == 'F' || path[j + 1] == 'f'))
                            || (path[j] == '5' && (path[j + 1] == 'C' || path[j + 1] == 'c'))))
                    {
                        result.Append('/');
                        i = j + 2;
                        continue;
                    }
                }
                result.Append(path[i]);
                i++;
            }
            return result.ToString();
        }

        // The last part of a path: the folders above it name the user, and the
        // first part of a share names a computer.
        private static string fileName(string text)
        {
            string path = text;
            bool address = startsWith(path, "file:");
            if (address)
            {
                // An address ends its path at a query or a fragment.
                int cut = path.IndexOfAny(new[] { '?', '#' });
                // A path put behind "file:" as it is may hold '#' in a folder
                // name. Then the path goes on behind it, and what stands
                // before it ends in a folder. With a separator behind the
                // '#' the text can be read both ways, and neither part is
                // surely a file name.
                if (cut >= 0 && path[cut] == '#'
                    && decodeSeparators(path.Substring(cut)).IndexOfAny(Separators) >= 0)
                    return "";
                if (cut >= 0)
                    path = path.Substring(0, cut);
                path = path.Substring("file:".Length);
                // A separator may be written encoded. Left as it is, the
                // whole path would count as the last part.
                path = decodeSeparators(path);
            }
            // Two separators in front name a computer first, and so do four or
            // more, the other spelling of a share. Three are the root of this
            // computer: what follows is a file.
            string rest = path.TrimStart('/', '\\');
            int leading = path.Length - rest.Length;
            bool share = leading == 2 || leading >= 4;
            // "\\?\" and "\\.\" only say how the path that follows is to be
            // read. It is a drive path, or its first part names a computer
            // (after "UNC\") or a device.
            if (share && rest.Length > 1 && (rest[0] == '?' || rest[0] == '.') && isSeparator(rest[1]))
            {
                rest = rest.Substring(2).TrimStart(Separators);
                if (startsWith(rest, "UNC") && rest.Length > 3 && isSeparator(rest[3]))
                    rest = rest.Substring(4).TrimStart(Separators);
                share = !(rest.Length > 1 && rest[1] == ':');
            }
            if (!address)
            {
                // No file name holds '?', so in a drive or share path it starts
                // a query all the same. '#' does not: there it is a character
                // of a folder or file name like any other.
                int query = rest.IndexOf('?');
                if (query >= 0)
                    rest = rest.Substring(0, query);
            }
            // A share that names only a computer, or a device path of one
            // part, is no file.
            if (share && rest.IndexOfAny(Separators) < 0)
                return "";
            return rest.Substring(rest.LastIndexOfAny(Separators) + 1);
        }

        private static string cap(string text) =>
            text.Length > Longest ? text.Substring(0, Longest) + "..." : text;
    }
}
