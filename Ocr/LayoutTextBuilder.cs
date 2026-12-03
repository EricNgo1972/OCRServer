using System.Text;

namespace OCRServer.Ocr;

/// <summary>
/// Rebuilds page text from word positions so it reads like the printed page:
/// rows in top-to-bottom order, words left to right, horizontal position kept with spaces
/// (like <c>pdftotext -layout</c>), and a blank line where the page has a large vertical gap.
///
/// Tesseract's own text output follows its block segmentation, which on invoices often reads
/// column by column and separates item descriptions from their quantities and amounts.
/// </summary>
public static class LayoutTextBuilder
{
    /// <summary>Words whose vertical centres differ by less than this fraction of the line height share a row.</summary>
    private const double SameRowTolerance = 0.5;

    /// <summary>A vertical gap larger than this many median line heights becomes a blank line.</summary>
    private const double BlankLineGap = 1.5;

    public static string Build(IReadOnlyList<OcrWord> words)
    {
        if (words.Count == 0)
            return string.Empty;

        double charWidth = Median(words.Select(w => (double)w.Width / Math.Max(1, w.Text.Length)));
        double medianHeight = Median(words.Select(w => (double)w.Height));
        if (charWidth <= 0) charWidth = 1;
        if (medianHeight <= 0) medianHeight = 1;

        int leftMargin = words.Min(w => w.Left);

        // Residual tilt or page curl makes a row drift up or down across the page, so the right end
        // of one row can sit at the height of the next row's left end. Tesseract's own lines follow the
        // text locally: their median slope is used to level every word before grouping into rows.
        double slope = EstimateSlope(words);
        double Level(OcrWord w) => w.Top + w.Height / 2.0 - slope * (w.Left + w.Width / 2.0 - leftMargin);

        // Group words into rows by (levelled) vertical centre. A word joins the nearest recent row
        // within tolerance that has nothing at the same horizontal position: two words stacked
        // above each other are never on the same row, even in tightly spaced tables.
        var rows = new List<Row>();
        foreach (var word in words.OrderBy(Level))
        {
            double centre = Level(word);
            Row? target = null;
            double bestDistance = double.MaxValue;
            for (int i = rows.Count - 1; i >= Math.Max(0, rows.Count - 3); i--)
            {
                var row = rows[i];
                double distance = Math.Abs(row.Centre - centre);
                double tolerance = SameRowTolerance * Math.Max(medianHeight, row.Height);
                if (distance <= tolerance && distance < bestDistance && !row.OverlapsHorizontally(word))
                {
                    target = row;
                    bestDistance = distance;
                }
            }

            if (target != null)
                target.Add(word, centre);
            else
                rows.Add(new Row(word, centre));
        }
        rows.Sort((x, y) => x.Centre.CompareTo(y.Centre));

        var sb = new StringBuilder();
        Row? previous = null;
        foreach (var row in rows)
        {
            if (previous != null && row.Centre - previous.Centre - (row.Height + previous.Height) / 2 > BlankLineGap * medianHeight)
                sb.Append('\n');

            var line = new StringBuilder();
            foreach (var word in row.Words.OrderBy(w => w.Left))
            {
                int column = (int)Math.Round((word.Left - leftMargin) / charWidth);
                if (line.Length > 0 && line.Length >= column)
                    line.Append(' ');
                else if (line.Length < column)
                    line.Append(' ', column - line.Length);
                line.Append(word.Text);
            }

            sb.Append(line.ToString().TrimEnd()).Append('\n');
            previous = row;
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>Median slope (dy/dx) of Tesseract lines that span a reasonable width.</summary>
    private static double EstimateSlope(IReadOnlyList<OcrWord> words)
    {
        var slopes = new List<double>();
        foreach (var line in words.GroupBy(w => (w.Block, w.Paragraph, w.Line)))
        {
            var ordered = line.OrderBy(w => w.Left).ToList();
            if (ordered.Count < 2)
                continue;
            var first = ordered[0];
            var last = ordered[^1];
            double dx = (last.Left + last.Width / 2.0) - (first.Left + first.Width / 2.0);
            if (dx < 10 * Math.Max(first.Height, last.Height))
                continue;
            double dy = (last.Top + last.Height / 2.0) - (first.Top + first.Height / 2.0);
            slopes.Add(dy / dx);
        }
        // Ignore implausible values (> ~6 degrees): those are mis-grouped lines, not tilt.
        slopes.RemoveAll(v => Math.Abs(v) > 0.1);
        return slopes.Count >= 3 ? Median(slopes) : 0.0;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
    }

    private sealed class Row
    {
        private readonly List<double> _centres = [];

        public List<OcrWord> Words { get; } = [];
        public double Centre { get; private set; }
        public double Height { get; private set; }

        public Row(OcrWord first, double centre) => Add(first, centre);

        public void Add(OcrWord word, double centre)
        {
            Words.Add(word);
            _centres.Add(centre);
            Centre = _centres.Average();
            Height = Words.Max(w => w.Height);
        }

        public bool OverlapsHorizontally(OcrWord word)
        {
            foreach (var w in Words)
            {
                int overlap = Math.Min(w.Left + w.Width, word.Left + word.Width) - Math.Max(w.Left, word.Left);
                if (overlap > 0.3 * Math.Min(w.Width, word.Width))
                    return true;
            }
            return false;
        }
    }
}
