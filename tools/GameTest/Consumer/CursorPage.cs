using System;
using System.IO;
using System.Text;

namespace WebOverlay.GameTest
{
    /// <summary>
    /// The page of the "Cursor hud": a port of the real-pointer page of the
    /// library's cursor-churn probe, in the structure and with the CSS
    /// semantics of that page. Two boxes with different image cursors
    /// (different picture AND different hotspot, so they can be told apart
    /// from outside the process), a plain box with the default cursor, and the
    /// :active rules that swap the two images while a box is pressed. Absolute
    /// layout in CSS pixels. The page counts mouseleave and mouseenter on its
    /// root element (what a recovery nudge of the library looks like to a page)
    /// and mousedown, mouseup and click per box, and reports its boxes and the
    /// device pixel ratio over the channel "regions".
    /// </summary>
    internal static class CursorPage
    {
        // Same pictures and hotspots as the probe: a 32x32 disc, red with the
        // hotspot at (2,2) and blue with the hotspot at (7,6), a white 3x3
        // square on the hotspot.
        private const int Size = 32;
        internal const int HotAX = 2, HotAY = 2, HotBX = 7, HotBY = 6;

        // The window that fits the page (pixels): the boxes end at 564 x 124
        // CSS px; the window is sized so that a device pixel ratio up to 2.0
        // still shows every box whole with the margin kept (window is in pixels, no DPI scaling).
        internal const int WindowWidth = 1200;
        internal const int WindowHeight = 400;

        internal static string Html()
        {
            string a = Convert.ToBase64String(Png(230, 40, 40, HotAX, HotAY));
            string b = Convert.ToBase64String(Png(40, 90, 230, HotBX, HotBY));
            return Template
                .Replace("@@A@@", "url(data:image/png;base64," + a + ") " + HotAX + " " + HotAY + ",auto")
                .Replace("@@B@@", "url(data:image/png;base64," + b + ") " + HotBX + " " + HotBY + ",auto");
        }

        // As the probe's page: the plain area has no cursor rule at all, the
        // image boxes carry theirs inline, and #imga:active / #imgb:active swap
        // the pictures with !important.
        private const string Template = @"<!doctype html><html><body style='margin:0;height:100vh;overflow:hidden;background:rgba(30,30,30,0.5)'>
<style>
#imga:active{cursor:@@B@@ !important}
#imgb:active{cursor:@@A@@ !important}
.box{position:absolute;top:24px;width:160px;height:100px;background:#3a6a8a}
</style>
<div id='imga' class='box' style='left:24px;cursor:@@A@@'></div>
<div id='imgb' class='box' style='left:214px;cursor:@@B@@'></div>
<div id='plain' class='box' style='left:404px'></div>
<script>
(function () {
  var boxes = [['A', 'imga', 'imageA'], ['B', 'imgb', 'imageB'], ['plain', 'plain', 'arrow']];
  var root = document.documentElement;
  var c = { leave: 0, enter: 0, leaveWithButton: 0 };
  root.addEventListener('mouseleave', function (ev) { c.leave++; if (ev.buttons !== 0) c.leaveWithButton++; });
  root.addEventListener('mouseenter', function () { c.enter++; });
  boxes.forEach(function (b) {
    var el = document.getElementById(b[1]);
    c[b[0] + '.down'] = 0; c[b[0] + '.up'] = 0; c[b[0] + '.click'] = 0;
    el.addEventListener('mousedown', function () { c[b[0] + '.down']++; });
    el.addEventListener('mouseup', function () { c[b[0] + '.up']++; });
    el.addEventListener('click', function () { c[b[0] + '.click']++; });
  });
  // devicePixelRatio|innerWidthxinnerHeight|name:kind:x,y,w,h;...  (CSS pixels, client area)
  function regions() {
    var list = boxes.map(function (b) {
      var r = document.getElementById(b[1]).getBoundingClientRect();
      return b[0] + ':' + b[2] + ':' + [r.left, r.top, r.width, r.height].map(Math.round).join(',');
    });
    return window.devicePixelRatio + '|' + window.innerWidth + 'x' + window.innerHeight + '|' + list.join(';');
  }
  var last = null;
  function send(force) {
    var now = regions();
    if (!force && now === last) return;
    last = now;
    try { overlay.send('regions', now); } catch (e) { }
  }
  // After load (a few times: a send made before the channel is up is lost; the
  // plugin ignores repeats) and again whenever the size or the ratio changes.
  send(true);
  window.addEventListener('load', function () { send(true); });
  setTimeout(function () { send(true); }, 300);
  setTimeout(function () { send(true); }, 1500);
  window.addEventListener('resize', function () { send(false); });
  setInterval(function () { send(false); }, 1000);
  overlay.onRequest('regions', function () { return regions(); });
  overlay.onRequest('counters', function () {
    var parts = [];
    for (var k in c) if (c.hasOwnProperty(k)) parts.push(k + '=' + c[k]);
    parts.push('dpr=' + window.devicePixelRatio);
    return parts.join(' ');
  });
})();
</script></body></html>";

        // A 32x32 RGBA PNG with stored (uncompressed) deflate blocks: no
        // System.Drawing in the game, and nothing to depend on.
        private static byte[] Png(byte r, byte g, byte b, int hotX, int hotY)
        {
            var raw = new byte[Size * (1 + Size * 4)];
            for (int y = 0; y < Size; y++)
            {
                int row = y * (1 + Size * 4);
                raw[row] = 0; // filter: none
                for (int x = 0; x < Size; x++)
                {
                    double dx = (x + 0.5 - Size / 2.0) / (Size / 2.0 - 2);
                    double dy = (y + 0.5 - Size / 2.0) / (Size / 2.0 - 2);
                    bool disc = dx * dx + dy * dy <= 1.0;
                    bool mark = Math.Abs(x - hotX) <= 1 && Math.Abs(y - hotY) <= 1;
                    int at = row + 1 + x * 4;
                    if (mark)
                    {
                        raw[at] = 255; raw[at + 1] = 255; raw[at + 2] = 255; raw[at + 3] = 255;
                    }
                    else if (disc)
                    {
                        raw[at] = r; raw[at + 1] = g; raw[at + 2] = b; raw[at + 3] = 255;
                    }
                }
            }

            using (var output = new MemoryStream())
            {
                output.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, 8);
                var header = new byte[13];
                BigEndian(header, 0, Size);
                BigEndian(header, 4, Size);
                header[8] = 8;  // bit depth
                header[9] = 6;  // colour type: RGBA
                Chunk(output, "IHDR", header);

                using (var z = new MemoryStream())
                {
                    z.WriteByte(0x78);
                    z.WriteByte(0x01);
                    z.WriteByte(0x01); // final stored block
                    z.WriteByte((byte)(raw.Length & 0xFF));
                    z.WriteByte((byte)(raw.Length >> 8));
                    z.WriteByte((byte)(~raw.Length & 0xFF));
                    z.WriteByte((byte)((~raw.Length >> 8) & 0xFF));
                    z.Write(raw, 0, raw.Length);
                    var sum = new byte[4];
                    BigEndian(sum, 0, (int)Adler32(raw));
                    z.Write(sum, 0, 4);
                    Chunk(output, "IDAT", z.ToArray());
                }

                Chunk(output, "IEND", new byte[0]);
                return output.ToArray();
            }
        }

        private static void Chunk(Stream stream, string type, byte[] data)
        {
            var length = new byte[4];
            BigEndian(length, 0, data.Length);
            stream.Write(length, 0, 4);
            byte[] name = Encoding.ASCII.GetBytes(type);
            stream.Write(name, 0, 4);
            stream.Write(data, 0, data.Length);
            uint crc = 0xFFFFFFFF;
            foreach (byte x in name)
                crc = CrcStep(crc, x);
            foreach (byte x in data)
                crc = CrcStep(crc, x);
            var tail = new byte[4];
            BigEndian(tail, 0, (int)~crc);
            stream.Write(tail, 0, 4);
        }

        private static uint CrcStep(uint crc, byte value)
        {
            crc ^= value;
            for (int i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            return crc;
        }

        private static uint Adler32(byte[] data)
        {
            uint a = 1, b = 0;
            foreach (byte x in data)
            {
                a = (a + x) % 65521;
                b = (b + a) % 65521;
            }
            return (b << 16) | a;
        }

        private static void BigEndian(byte[] target, int offset, int value)
        {
            target[offset] = (byte)(value >> 24);
            target[offset + 1] = (byte)(value >> 16);
            target[offset + 2] = (byte)(value >> 8);
            target[offset + 3] = (byte)value;
        }
    }
}
