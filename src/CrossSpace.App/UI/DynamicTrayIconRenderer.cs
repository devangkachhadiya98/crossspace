using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;

namespace CrossSpace.App.UI;

/// <summary>
/// Renders a live temperature badge icon for the Windows System Tray
/// while releasing Win32 HICON handles immediately on every update to prevent GDI handle leaks.
/// </summary>
public static class DynamicTrayIconRenderer
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static Icon CreateTempIcon(double tempC)
    {
        int rounded = (int)Math.Round(Math.Clamp(tempC, 0, 99));
        string text = rounded.ToString(CultureInfo.InvariantCulture);

        Color accent = tempC >= 89
            ? Color.FromArgb(255, 244, 63, 94)
            : tempC >= 76
                ? Color.FromArgb(255, 245, 158, 11)
                : Color.FromArgb(255, 16, 185, 129);

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Color.Transparent);

            using var bgBrush = new SolidBrush(Color.FromArgb(245, 13, 20, 34));
            using var borderPen = new Pen(accent, 2.2f);
            g.FillRectangle(bgBrush, 1, 1, 30, 30);
            g.DrawRectangle(borderPen, 1, 1, 29, 29);

            using var topBar = new SolidBrush(accent);
            g.FillRectangle(topBar, 2, 2, 28, 4);

            using var font = new Font("Segoe UI", 13.5f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var textBrush = new SolidBrush(Color.White);
            using var sf = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center
            };
            g.DrawString(text + "°", font, textBrush, new RectangleF(1, 5, 31, 26), sf);
        }

        IntPtr rawHicon = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(rawHicon);
            return (Icon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(rawHicon);
        }
    }
}
