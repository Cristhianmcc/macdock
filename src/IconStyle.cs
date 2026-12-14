using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace MacDock
{
    // Iconos parejos como en macOS:
    //  - cada icono ocupa el mismo espacio (Windows trae unos con mucho margen y otros pegados a la orilla)
    //  - los iconos viejos y chiquitos (programas sin icono grande) van sobre una placa redondeada clara,
    //    igual que hace macOS con los iconos que no siguen su forma; asi no se ven perdidos ni borrosos en medio de la nada.
    static class IconStyle
    {
        public static Bitmap MacLike(Bitmap src)
        {
            if (src == null) return null;
            try
            {
                int px = Math.Max(src.Width, src.Height);
                var bb = AlphaBounds(src);
                if (bb.Width <= 0 || bb.Height <= 0) return src;
                float fill = Math.Max(bb.Width, bb.Height) / (float)px;
                var dst = new Bitmap(px, px, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(dst))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    if (fill < 0.55f)
                    {
                        // icono viejo: placa redondeada clara con el icono en medio
                        float inset = px * 0.08f, size = px - inset * 2;
                        var tile = new RectangleF(inset, inset, size, size);
                        using (var path = Squircle(tile))
                        {
                            using (var sh = new SolidBrush(Color.FromArgb(40, 0, 0, 0)))
                            {
                                var st = g.Save(); g.TranslateTransform(0, px * 0.012f); g.FillPath(sh, path); g.Restore(st);
                            }
                            using (var br = new LinearGradientBrush(tile, Color.FromArgb(252, 252, 254), Color.FromArgb(226, 226, 232), 90f)) g.FillPath(br, path);
                            using (var pen = new Pen(Color.FromArgb(34, 0, 0, 0), Math.Max(1f, px / 128f))) g.DrawPath(pen, path);
                        }
                        float inner = size * 0.62f;
                        Draw(g, src, bb, new RectangleF(tile.X + (size - inner) / 2, tile.Y + (size - inner) / 2, inner, inner));
                    }
                    else
                    {
                        // icono normal: todos al mismo tamaño visual
                        float target = px * 0.90f;
                        float k = target / Math.Max(bb.Width, bb.Height);
                        if (k > 1.25f) k = 1.25f;   // agrandar poquito para no difuminar
                        float w = bb.Width * k, h = bb.Height * k;
                        Draw(g, src, bb, new RectangleF((px - w) / 2, (px - h) / 2, w, h));
                    }
                }
                return dst;
            }
            catch { return src; }
        }

        static void Draw(Graphics g, Bitmap src, Rectangle bb, RectangleF to)
        {
            // conservar la proporcion
            float k = Math.Min(to.Width / bb.Width, to.Height / bb.Height);
            float w = bb.Width * k, h = bb.Height * k;
            var r = new RectangleF(to.X + (to.Width - w) / 2, to.Y + (to.Height - h) / 2, w, h);
            using (var ia = new ImageAttributes())
            {
                ia.SetWrapMode(WrapMode.TileFlipXY);   // sin orillas raras al escalar
                g.DrawImage(src, new[] { r.Location, new PointF(r.Right, r.Top), new PointF(r.Left, r.Bottom) }, bb, GraphicsUnit.Pixel, ia);
            }
        }

        // forma de esquinas suaves como los iconos de macOS
        static GraphicsPath Squircle(RectangleF r)
        {
            var p = new GraphicsPath();
            float d = r.Width * 0.45f;
            p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // la parte del icono que realmente tiene dibujo (sin el margen transparente)
        static Rectangle AlphaBounds(Bitmap b)
        {
            int w = b.Width, h = b.Height, minX = w, minY = h, maxX = -1, maxY = -1;
            var data = b.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var row = new byte[w * 4];
                for (int y = 0; y < h; y++)
                {
                    Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), row, 0, row.Length);
                    for (int x = 0; x < w; x++)
                        if (row[x * 4 + 3] > 20)
                        {
                            if (x < minX) minX = x; if (x > maxX) maxX = x;
                            if (y < minY) minY = y; if (y > maxY) maxY = y;
                        }
                }
            }
            finally { b.UnlockBits(data); }
            return maxX < 0 ? Rectangle.Empty : Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
        }
    }
}
