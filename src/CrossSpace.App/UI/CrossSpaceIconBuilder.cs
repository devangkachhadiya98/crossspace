using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace CrossSpace.App.UI;

/// <summary>
/// Generates the multi-resolution (256, 64, 48, 32, 16) CrossSpace Windows .ico file
/// featuring a 3-segment notched ring emblem over a deep cobalt-slate squircle.
/// </summary>
public static class CrossSpaceIconBuilder
{
    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int wEventId, int uFlags, IntPtr dwItem1, IntPtr dwItem2);

    public static void GenerateMultiSizeIcon(string outputIcoPath)
    {
        int[] sizes = { 256, 64, 48, 32, 16 };
        var pngPayloads = new List<(int Size, byte[] PngBytes)>();

        foreach (int sz in sizes)
        {
            using var bmp = RenderEmblemBitmap(sz);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            pngPayloads.Add((sz, ms.ToArray()));
        }

        string? parentDir = Path.GetDirectoryName(outputIcoPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        using var outFs = new FileStream(outputIcoPath, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(outFs);

        bw.Write((ushort)0);
        bw.Write((ushort)1);
        bw.Write((ushort)pngPayloads.Count);

        int dataOffset = 6 + (16 * pngPayloads.Count);
        foreach (var (sz, bytes) in pngPayloads)
        {
            bw.Write((byte)(sz >= 256 ? 0 : sz));
            bw.Write((byte)(sz >= 256 ? 0 : sz));
            bw.Write((byte)0);
            bw.Write((byte)0);
            bw.Write((ushort)1);
            bw.Write((ushort)32);
            bw.Write((uint)bytes.Length);
            bw.Write((uint)dataOffset);
            dataOffset += bytes.Length;
        }

        foreach (var (_, bytes) in pngPayloads)
        {
            bw.Write(bytes);
        }
    }

    public static void RefreshWindowsShellIconCache()
    {
        try
        {
            SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);
        }
        catch { }
    }

    private static Bitmap RenderEmblemBitmap(int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.Clear(Color.Transparent);

        float s = size;
        float pad = s * 0.05f;
        float box = s - pad * 2f;
        float cornerR = s * 0.24f;

        using (var bgPath = CreateRoundedRect(pad, pad, box, box, cornerR))
        {
            using var bgBrush = new LinearGradientBrush(
                new PointF(0, 0),
                new PointF(s, s),
                Color.FromArgb(255, 14, 20, 34),
                Color.FromArgb(255, 6, 9, 17));
            g.FillPath(bgBrush, bgPath);

            using var glowPath = new GraphicsPath();
            glowPath.AddEllipse(s * 0.14f, s * 0.14f, s * 0.72f, s * 0.72f);
            using var pgb = new PathGradientBrush(glowPath)
            {
                CenterColor = Color.FromArgb(62, 56, 189, 248),
                SurroundColors = new[] { Color.FromArgb(0, 56, 189, 248) }
            };
            g.FillPath(pgb, glowPath);

            using var rimPen = new Pen(Color.FromArgb(145, 56, 189, 248), Math.Max(1f, s * 0.024f));
            g.DrawPath(rimPen, bgPath);
        }

        float cx = s * 0.5f;
        float cy = s * 0.5f;
        float ringRadius = s * 0.285f;
        float ringThickness = Math.Max(2.2f, s * 0.125f);
        var ringRect = new RectangleF(cx - ringRadius, cy - ringRadius, ringRadius * 2f, ringRadius * 2f);

        using var segGrad = new LinearGradientBrush(
            new PointF(pad, pad),
            new PointF(s - pad, s - pad),
            Color.FromArgb(255, 248, 252, 255),
            Color.FromArgb(255, 56, 189, 248));

        using var ringPen = new Pen(segGrad, ringThickness)
        {
            StartCap = LineCap.Flat,
            EndCap = LineCap.Flat
        };

        float[] startAngles = { -78f, 42f, 162f };
        foreach (float ang in startAngles)
        {
            g.DrawArc(ringPen, ringRect, ang, 96f);
        }

        float coreR = Math.Max(1.6f, s * 0.068f);
        using var coreBrush = new SolidBrush(Color.FromArgb(255, 56, 189, 248));
        g.FillEllipse(coreBrush, cx - coreR, cy - coreR, coreR * 2f, coreR * 2f);

        return bmp;
    }

    private static GraphicsPath CreateRoundedRect(float x, float y, float w, float h, float r)
    {
        float d = r * 2f;
        var path = new GraphicsPath();
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
