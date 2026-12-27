// Zeichnet das Symbol des Installers (Mond mit orangefarbener Kehrspur) in eine .ico-Datei.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

static class IconMaker
{
    static byte[] Png(int n)
    {
        using (var b = new Bitmap(n, n, PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(b))
        using (var m = new MemoryStream())
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform(n / 64f, n / 64f);
            using (var back = new SolidBrush(Color.FromArgb(24, 25, 33)))
            using (var p = Round(1, 1, 62, 62, 14)) g.FillPath(back, p);
            using (var moon = new SolidBrush(Color.FromArgb(242, 237, 228))) g.FillEllipse(moon, 10, 10, 44, 44);
            using (var crater = new SolidBrush(Color.FromArgb(205, 199, 190)))
            {
                g.FillEllipse(crater, 17, 19, 9, 9);
                g.FillEllipse(crater, 36, 14, 6, 6);
                g.FillEllipse(crater, 43, 27, 7, 7);
            }
            using (var clip = new GraphicsPath())
            {
                clip.AddEllipse(10, 10, 44, 44);
                g.SetClip(clip);
                using (var lane = new Pen(Color.FromArgb(255, 122, 46), 7f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    g.DrawLines(lane, new[] { new PointF(6, 38), new PointF(44, 38), new PointF(44, 49), new PointF(14, 49) });
                g.ResetClip();
            }
            b.Save(m, ImageFormat.Png);
            return m.ToArray();
        }
    }

    static GraphicsPath Round(float x, float y, float w, float h, float r)
    {
        var p = new GraphicsPath();
        r *= 2;
        p.AddArc(x, y, r, r, 180, 90);
        p.AddArc(x + w - r, y, r, r, 270, 90);
        p.AddArc(x + w - r, y + h - r, r, r, 0, 90);
        p.AddArc(x, y + h - r, r, r, 90, 90);
        p.CloseFigure();
        return p;
    }

    static void Main(string[] a)
    {
        int[] sizes = { 16, 24, 32, 48, 64, 256 };
        var images = new List<byte[]>();
        foreach (int n in sizes) images.Add(Png(n));
        using (var w = new BinaryWriter(File.Create(a[0])))
        {
            w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
            int at = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                w.Write((byte)(sizes[i] & 255)); w.Write((byte)(sizes[i] & 255)); w.Write((short)0);
                w.Write((short)1); w.Write((short)32); w.Write(images[i].Length); w.Write(at);
                at += images[i].Length;
            }
            foreach (byte[] b in images) w.Write(b);
        }
    }
}
