using System.Linq;

/// <summary>
/// The inputs of the test of the library's address formatter (WebOverlay.LogAddress).
/// One table, two readers: the probe mode log-format runs it outside the game and
/// judges every text, and the format check of the in-game test plugin runs it on
/// the runtime the game runs on and logs what differs there.
///
/// "MARK" stands in the user names, passwords, queries, fragments and most of
/// the folder and computer names of the inputs. No expected text holds it. The
/// rows LF1 to LF5 are judged by their whole text, the row LF6 by the marker.
/// </summary>
internal static class LogFormatCases
{
    internal const string Marker = "MARK";

    internal sealed class Row
    {
        internal readonly string Label;

        /// <summary>An input, the text it has to give, the next input, and so on.</summary>
        internal readonly string[] Pairs;

        internal Row(string label, params string[] pairs)
        {
            Label = label;
            Pairs = pairs;
        }
    }

    /// <summary>The rows LF1 to LF5: every input with the text the formatter has to give.</summary>
    internal static Row[] Exact()
    {
        string nineDeep = "%" + string.Concat(Enumerable.Repeat("25", 9)) + "2F";
        string longPath = "https://example.com/" + new string('a', 300);
        return new[]
        {
            new Row("LF1 http and https: scheme, host, port and path stay in the spelling given; user name, password,"
                + " query and fragment go, and a query leaves '?...'; tabs and line breaks are dropped; backslashes after the"
                + " scheme count as slashes",
                "https://example.com/a/b.html", "https://example.com/a/b.html",
                "https://MARKU:MARKP@example.com:8443/a/b.html?token=MARKQ#MARKF", "https://example.com:8443/a/b.html?...",
                "http://MARKU@127.0.0.1:8080/x#MARKF", "http://127.0.0.1:8080/x",
                "https://example.com?MARKQ", "https://example.com?...",
                "https://example.com/#MARKF", "https://example.com/",
                "  https://example.com/p  ", "https://example.com/p",
                "HTTPS://Example.COM/Path?MARKQ", "HTTPS://Example.COM/Path?...",
                "https://example.com/a@b/c?MARKQ", "https://example.com/a@b/c?...",
                "https://example.com?mail=MARK@example.org", "https://example.com?...",
                "https://example.com#MARK@example.org", "https://example.com",
                "http://MARKU:MARKP@[::1]:8080/p?MARKQ", "http://[::1]:8080/p?...",
                "https://[::1]/p?MARKQ", "https://[::1]/p?...",
                "ws://MARKU@example.com/s?MARKQ", "ws://example.com/s?...",
                "https://exam\tple.com/a\r\nb?MARKQ", "https://example.com/ab?...",
                "https:\\\\MARKU:MARKP@example.com/p?MARKQ", "https:\\\\example.com/p?...",
                "a1+b.c://MARKU:MARKP@example.com/p?MARKQ", "a1+b.c://example.com/p?...",
                "https://localhost:8080/@scope/client", "https://localhost:8080/@scope/client",
                "http://localhost:8080?mail=MARK@example.org", "http://localhost:8080?...",
                "https://example.com:/p", "https://example.com:/p",
                "http:\\\\MARKU:MARKP@example.com/p", "http:\\\\example.com/p",
                "ws:\\\\MARKU:MARKP@example.com/p", "ws:\\\\example.com/p",
                "wss:\\\\MARKU:MARKP@example.com/p", "wss:\\\\example.com/p",
                "ftp:\\\\MARKU:MARKP@example.com/p", "ftp:\\\\example.com/p"),

            new Row("LF2 an address without host and path is named by its scheme only, and only when the scheme is"
                + " one known to be written that way; a data: address by its kind; about: addresses are printed",
                "data:text/html,<p>MARK</p>", "a data: address",
                "DATA:text/plain,MARK", "a data: address",
                "javascript:alert('MARK')", "a javascript: address",
                "mailto:MARK@example.com", "a mailto: address",
                "view-source:https://MARKU@example.com/", "a view-source: address",
                "javascript:/MARK/.test(document.title)", "a javascript: address",
                "tel:MARK", "a tel: address",
                "sms:MARK", "a sms: address",
                "urn:isbn:MARK", "a urn: address",
                "filesystem:https://MARKU@example.com/temporary/x", "a filesystem: address",
                "MARKUSER:MARKP@nas.example", "an unreadable address",
                "MARKSERVER:8080/page.html", "an unreadable address",
                "rtsp:\\\\MARKU:MARKP@nas.example/p", "an unreadable address",
                "about:blank", "about:blank",
                "about:srcdoc#x", "about:srcdoc#x"),

            new Row("LF3 a file is named by its last part, whether written as an address, a drive path or a share"
                + " in any of its spellings: no folder, no computer, no query, no fragment; in a drive path '#' is part"
                + " of a name; in an address a separator may be written encoded, and '#' with a separator behind it"
                + " leaves no name",
                "file:///C:/Users/MARKUSER/pages/page.html", "file:page.html",
                "file:///C:/Users/MARKUSER/page.html?MARKQ#MARKF", "file:page.html",
                "FILE:///C:/Users/MARKUSER/page.html", "file:page.html",
                "file://MARKSERVER/share/page.html", "file:page.html",
                "C:\\Users\\MARKUSER\\page.html", "file:page.html",
                "C:/Users/MARKUSER/page.html", "file:page.html",
                "C:\\Users\\MARK#USER\\page.html", "file:page.html",
                "C:\\pages\\MARKUSER\\a#b.html", "file:a#b.html",
                "\\\\MARKSERVER\\share\\page.html", "file:page.html",
                "\\\\MARKSERVER", "file:",
                "file:///C:/Users/MARKUSER/", "file:",
                "file:///C%3A%5CUsers%5CMARKUSER%5Cpage.html", "file:page.html",
                "file:///C:/Users/MARKUSER%2fpage.html", "file:page.html",
                "file:////MARKSERVER", "file:",
                "file:////MARKSERVER/share/page.html", "file:page.html",
                "C:\\pages\\page.html?token=MARKQ", "file:page.html",
                "C:\\pages\\page.html?token=a/MARKQ", "file:page.html",
                "\\\\MARKSERVER\\share\\page.html?user=C:\\Users\\MARKUSER", "file:page.html",
                "//MARKSERVER/MARKFOLDER/page.html?at=12:00", "file:page.html",
                "//MARKSERVER", "file:",
                "\\\\?\\C:\\Users\\MARKUSER\\page.html", "file:page.html",
                "\\\\?\\UNC\\MARKSERVER", "file:",
                "\\\\?\\UNC\\MARKSERVER\\share\\page.html", "file:page.html",
                "\\\\.\\UNC\\MARKSERVER", "file:",
                "file:/\t/MARKSERVER", "file:",
                "file://MARKSERVER", "file:",
                "file://MARKU:MARKP@MARKSERVER/share/page.html", "file:page.html",
                "file:///C:/pages/page.html#MARKF", "file:page.html",
                "file:///C:%255CUsers%255CMARKUSER%255Cpage.html", "file:page.html",
                "file:///C:%25255CUsers%25255CMARKUSER%25255Cpage.html", "file:page.html",
                "file:///C:" + nineDeep + "Users" + nineDeep + "MARKUSER" + nineDeep + "page.html", "file:page.html",
                "file:///C:/Users/MARKUSER%2Fpage.html", "file:page.html",
                "file:///C:/Users/MARKUSER%5cpage.html", "file:page.html",
                "file:///C:/pages/50%25.html", "file:50%25.html",
                "file:///page.html", "file:page.html",
                "\\/MARKSERVER\\share\\page.html", "file:page.html",
                "\\\\?\\unc\\MARKSERVER", "file:",
                "\\\\?\\UNC\\\\MARKSERVER", "file:",
                "\\\\?\\\\UNC\\MARKSERVER", "file:",
                "file://./UNC//MARKSERVER", "file:",
                "file://///MARKSERVER", "file:",
                "file:///C:/Users/MARKUSER#1/page.html", "file:",
                "file://MARKSERVER/MARKSHARE#1/page.html", "file:",
                "file:///C:/Users/MARKUSER#1%2Fpage.html", "file:",
                "file:///C:/pages/page.html#/MARKROUTE", "file:",
                "file:///C:/pages/page.html?next=/home#MARKF/x", "file:page.html",
                "file:///C:\\Users\\MARKUSER#1\\page.html", "file:",
                "\\\\?\\\\\\MARKSERVER", "file:",
                "\\\\.\\MARKDEVICE", "file:",
                "\\\\?\\Volume{0f1e}\\MARKFOLDER\\page.html", "file:page.html"),

            new Row("LF4 a blob: address shows the address behind its prefix, cut the same way; a second prefix is"
                + " not followed",
                "blob:https://example.com/0f1e2d3c", "blob:https://example.com/0f1e2d3c",
                "blob:https://MARKU:MARKP@example.com/id?MARKQ#MARKF", "blob:https://example.com/id?...",
                "BLOB:https://example.com/id", "BLOB:https://example.com/id",
                "blob:blob:https://example.com/MARK", "a blob: address",
                "blob:data:text/html,MARK", "blob:a data: address"),

            new Row("LF5 no address stays no address; text that is no address, has no scheme before its first"
                + " colon, has a host ending in a backslash, a port that is not digits, or an '@' behind a host that"
                + " ends in a colon or has user information is called unreadable; a long one is cut after 200"
                + " characters",
                null, null,
                "", "an unreadable address",
                "   ", "an unreadable address",
                "not an address", "an unreadable address",
                "C|/Users/MARKUSER/a:b", "an unreadable address",
                "C|/Users/MARKUSER/a://b", "an unreadable address",
                "news://MARKU:pa/MARKP@nas.example", "an unreadable address",
                "foo://MARKU:MARKP]/x@nas.example", "an unreadable address",
                "https://example.com:80a/MARK@x", "an unreadable address",
                "1http://MARKU@example.com/", "an unreadable address",
                "https://", "an unreadable address",
                "http://MARKU:#MARKP@nas.example/", "an unreadable address",
                "http://MARKU:?MARKP@nas.example/", "an unreadable address",
                "http://MARKU:/MARKP@nas.example", "an unreadable address",
                "http://MARKDOMAIN\\MARKU:MARKP@nas.example/", "an unreadable address",
                "https://example.com\\a@b", "an unreadable address",
                "https://MARKU@example.com:/MARKP@nas.example", "an unreadable address",
                "ftp://MARKU@example.com:#MARKP@nas.example/", "an unreadable address",
                "https://MARKU:P@MARKss/MARKw0rd@example.com/x", "an unreadable address",
                "https://MARKU:MARKP@example.com/a/@scope/x", "an unreadable address",
                "C:\\" + new string('a', 300), ("file:" + new string('a', 300)).Substring(0, 200) + "...",
                "about:" + new string('a', 300), ("about:" + new string('a', 300)).Substring(0, 200) + "...",
                "blob:" + longPath, ("blob:" + longPath).Substring(0, 200) + "...",
                longPath, longPath.Substring(0, 200) + "...",
                longPath + "?MARKQ", longPath.Substring(0, 200) + "...",
                longPath.Substring(0, 170) + "?MARKQ", longPath.Substring(0, 170) + "?..."),
        };
    }

    /// <summary>
    /// The row LF6: addresses whose reading is the runtime's to decide. Whatever
    /// comes back, it is text, it is at most 203 characters, and no marker is in it.
    /// </summary>
    internal static string[] Odd()
    {
        return new[]
        {
            "blob:", "blob:null/MARK-0f1e", "blob: blob:https://example.com/MARK", "https://MARKU@MARKP@example.com/x", "blob:blob:blob:blob:https://example.com/MARK",
            "https:\\\\MARKU:MARKP@example.com\\p?MARKQ", "https://MARKU:MARKP@/p", "https://:MARKP@example.com",
            "https://MARKU.example.com:MARKP@example.org/p#MARKF", "http://[::1", "file:", "file://", "C:\\", "\\\\",
            "rtsp://MARKD\\MARKU:MARKP@example.com/x", "view-source:https://MARKU:MARKP@example.com/",
            "filesystem:https://MARKU:MARKP@example.com/temporary/x?MARKQ", "file://?/C:/Users/MARKUSER/page.html",
            "\\\\?MARKSERVER\\share",
            "about:", ":", "://MARK", "https://", "https://?MARKQ", "https://#MARKF", "xy:" + new string('/', 400) + "host", "https:example.com?MARKQ",
            new string('b', 5000) + "://example.com/", new string('b', 150) + "://MARKU@example.com/?MARKQ",
            "https://MARKU" + new string('u', 5000) + ":MARKP@example.com/p",
            string.Concat(Enumerable.Repeat("blob:", 2000)) + "https://example.com/MARK",
        };
    }
}
