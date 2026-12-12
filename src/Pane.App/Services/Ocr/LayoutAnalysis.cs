using System.Text;
using Pane.Contracts;

namespace Pane.Services.Ocr;

internal static class LayoutAnalysis
{
    static bool Vertical(OcrTextLine line) => line.Bounds.Height > line.Bounds.Width * 1.6 && line.Text.Trim().EnumerateRunes().Count() >= 2;
    static int Center(ScreenRect r) => r.X + r.Width / 2;
    static double Median(IEnumerable<int> values)
    {
        var sorted = values.Order().ToArray();
        return (sorted[sorted.Length / 2] + sorted[(sorted.Length - 1) / 2]) * .5;
    }

    static bool CanJoin(List<OcrTextLine> paragraph, OcrTextLine line)
    {
        var first = paragraph[0].Bounds;
        var previous = paragraph[^1].Bounds;
        var next = line.Bounds;
        if (Vertical(line) || Vertical(paragraph[^1])) return false;
        int height = Math.Min(previous.Height, next.Height);
        int gap = next.Y - previous.Bottom;
        if (height < 1 || Math.Max(previous.Height, next.Height) > height * 1.35 || gap < -height * .15 || gap > height * .75) return false;
        // 两个短标签即便碰巧上下对齐，也不组成段落。
        if (Math.Max(previous.Width, next.Width) < height * 5 || Math.Min(previous.Right, next.Right) - Math.Max(previous.X, next.X) < height) return false;
        if (Math.Abs(next.X - first.X) > height * .5 && Math.Abs(Center(next) - Center(first)) > height * .5) return false;
        if (paragraph.Count < 2) return true;
        int lastPitch = previous.Bottom - paragraph[^2].Bounds.Bottom;
        return Math.Abs(next.Bottom - previous.Bottom - lastPitch) <= height * .4;
    }

    internal static OcrLayout Build(ScreenshotImage image, OcrRecognitionResult result, double? angle, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (result.Outcome != OcrOutcome.Text) return new(result, [], angle);
        var paragraphs = new List<List<OcrTextLine>>();
        var active = new List<List<OcrTextLine>>();
        foreach (var line in result.Lines.OrderBy(l => l.Bounds.Y).ThenBy(l => l.Bounds.X))
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line.Text) || line.Bounds.Width < 1 || line.Bounds.Height < 1) continue;
            active.RemoveAll(p => p[^1].Bounds.Bottom + p[^1].Bounds.Height < line.Bounds.Y);
            var group = active.Where(p => CanJoin(p, line)).MinBy(p => Math.Abs(p[^1].Bounds.X - line.Bounds.X));
            if (group == null) { group = []; paragraphs.Add(group); active.Add(group); }
            group.Add(line);
        }
        var blocks = new List<OcrBlock>();
        foreach (var lines in paragraphs)
        {
            ct.ThrowIfCancellationRequested();
            int x = lines.Min(l => l.Bounds.X), y = lines[0].Bounds.Y;
            var box = new ScreenRect(x, y, lines.Max(l => l.Bounds.Right) - x, lines.Max(l => l.Bounds.Bottom) - y);
            double pitch = lines.Count == 1 ? box.Height * 1.2 : Median(lines.Zip(lines.Skip(1), (a, b) => b.Bounds.Bottom - a.Bounds.Bottom));
            var align = lines.Count > 1 && lines.Max(l => l.Bounds.X) - x > pitch * .25 &&
                lines.Max(l => Center(l.Bounds)) - lines.Min(l => Center(l.Bounds)) < pitch * .5 ? OcrAlign.Center : OcrAlign.Left;
            var text = new StringBuilder();
            foreach (var line in lines)
            {
                string next = line.Text.Trim();
                if (text.Length > 0 && !(Cjk(text[^1]) && Cjk(next[0]))) text.Append(' ');
                text.Append(next);
            }
            var (background, foreground, kind, gradient) = Colors(image, box, ct);
            blocks.Add(new(blocks.Count, text.ToString(), box, lines, pitch, background, foreground, kind, align, Vertical(lines[0]), gradient));
        }
        return new(result, blocks, angle);
    }

    static bool Cjk(char c) => c is >= '\u2e80' and <= '\u9fff' or >= '\uac00' and <= '\ud7af' or >= '\uf900' and <= '\ufaff';

    readonly record struct Color(double R, double G, double B)
    {
        public uint Rgb => (uint)Math.Round(R) << 16 | (uint)Math.Round(G) << 8 | (uint)Math.Round(B);
        public double Distance(Color b) => Math.Max(Math.Abs(R - b.R), Math.Max(Math.Abs(G - b.G), Math.Abs(B - b.B)));
        public Color Mix(Color b, double t) => new(R + (b.R - R) * t, G + (b.G - G) * t, B + (b.B - B) * t);
    }

    static (uint, uint, OcrBackdrop, OcrGradient?) Colors(ScreenshotImage image, ScreenRect box, CancellationToken ct)
    {
        Color Pixel(int x, int y)
        {
            int i = 4 * (Math.Clamp(y, 0, image.Height - 1) * image.Width + Math.Clamp(x, 0, image.Width - 1));
            return new(image.Pixels[i + 2], image.Pixels[i + 1], image.Pixels[i]);
        }
        var rim = new List<(double X, double Y, Color Color)>();
        int nx = Math.Clamp(box.Width, 2, 65), ny = Math.Clamp(box.Height, 2, 65);
        for (int i = 0; i < nx; i++)
        {
            double t = (double)i / (nx - 1);
            int x = box.X + (int)Math.Round((box.Width - 1) * t);
            rim.Add((t, 0, Pixel(x, box.Y - 1)));
            rim.Add((t, 1, Pixel(x, box.Bottom)));
        }
        for (int i = 0; i < ny; i++)
        {
            double t = (double)i / (ny - 1);
            int y = box.Y + (int)Math.Round((box.Height - 1) * t);
            rim.Add((0, t, Pixel(box.X - 1, y)));
            rim.Add((1, t, Pixel(box.Right, y)));
        }
        static Color Mean(IEnumerable<Color> colors)
        {
            var all = colors.ToArray();
            return new(all.Average(c => c.R), all.Average(c => c.G), all.Average(c => c.B));
        }
        Color bg = Mean(rim.Select(p => p.Color));
        double uniformError = rim.Average(p => Math.Pow(p.Color.Distance(bg), 2));
        var kind = uniformError < 36 ? OcrBackdrop.Solid : OcrBackdrop.Complex;
        OcrGradient? gradient = null;
        if (kind == OcrBackdrop.Complex)
        {
            foreach (bool vertical in new[] { false, true })
            {
                Color start = Mean(rim.Where(p => (vertical ? p.Y : p.X) == 0).Select(p => p.Color));
                Color end = Mean(rim.Where(p => (vertical ? p.Y : p.X) == 1).Select(p => p.Color));
                if (start.Distance(end) < 12 || rim.Average(p => Math.Pow(p.Color.Distance(start.Mix(end, vertical ? p.Y : p.X)), 2)) > 64) continue;
                kind = OcrBackdrop.Gradient;
                gradient = new(start.Rgb, end.Rgb, vertical);
                break;
            }
        }
        var counts = new Dictionary<uint, int>();
        for (int y = box.Y; y < box.Bottom; y += Math.Max(1, box.Height / 96))
        {
            ct.ThrowIfCancellationRequested();
            for (int x = box.X; x < box.Right; x += Math.Max(1, box.Width / 192))
            {
                Color pixel = Pixel(x, y);
                if (pixel.Distance(bg) < 32) continue;
                uint color = pixel.Rgb;
                counts[color] = counts.GetValueOrDefault(color) + 1;
            }
        }
        uint fg = counts.Count > 0 ? counts.MaxBy(p => p.Value * Math.Pow(new Color(p.Key >> 16, (p.Key >> 8) & 255, p.Key & 255).Distance(bg), 2)).Key
            : bg.R * .299 + bg.G * .587 + bg.B * .114 > 128 ? 0x1B1B1Bu : 0xF5F5F5u;
        return (bg.Rgb, fg, kind, gradient);
    }
}
