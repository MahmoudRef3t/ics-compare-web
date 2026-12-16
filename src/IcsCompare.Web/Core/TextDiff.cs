namespace IcsCompare.Web.Core;

public enum LineStatus { Same, Added, Removed, Changed }

public sealed class DiffLine
{
    public int? SourceLine { get; init; }
    public int? TargetLine { get; init; }
    public string? SourceText { get; init; }
    public string? TargetText { get; init; }
    public LineStatus Status { get; init; }
    public string? SourceHighlight { get; init; }
    public string? TargetHighlight { get; init; }
    public bool IsGap { get; init; }
    public int GapCount { get; init; }
}

public static class TextDiff
{
    private const int MaxLinesForFullDiff = 6000;

    public static List<DiffLine> Compute(string? source, string? target, bool collapse = true)
    {
        var a = Split(source);
        var b = Split(target);
        if (a.Length > MaxLinesForFullDiff || b.Length > MaxLinesForFullDiff)
            return Fallback(a, b);
        return Lcs(a, b, collapse);
    }

    private static string[] Split(string? s) =>
        string.IsNullOrEmpty(s) ? Array.Empty<string>() : s.Replace("\r\n", "\n").Split('\n');

    private static List<DiffLine> Lcs(string[] a, string[] b, bool collapse = true)
    {
        int n = a.Length, m = b.Length;
        var lcs = new int[n + 1, m + 1];
        for (int i = n - 1; i >= 0; i--)
            for (int j = m - 1; j >= 0; j--)
                lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);

        var rows = new List<DiffLine>(n + m);
        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (a[x] == b[y])
            {
                rows.Add(new DiffLine { SourceLine = x + 1, TargetLine = y + 1, SourceText = a[x], TargetText = b[y], Status = LineStatus.Same });
                x++; y++;
            }
            else if (lcs[x + 1, y] >= lcs[x, y + 1])
            {
                rows.Add(new DiffLine { SourceLine = x + 1, SourceText = a[x], Status = LineStatus.Removed });
                x++;
            }
            else
            {
                rows.Add(new DiffLine { TargetLine = y + 1, TargetText = b[y], Status = LineStatus.Added });
                y++;
            }
        }
        while (x < n) { rows.Add(new DiffLine { SourceLine = x + 1, SourceText = a[x], Status = LineStatus.Removed }); x++; }
        while (y < m) { rows.Add(new DiffLine { TargetLine = y + 1, TargetText = b[y], Status = LineStatus.Added }); y++; }

        PairAdjacent(rows);
        return collapse ? Collapse(rows) : rows;
    }

    /// A run of removed lines followed by a run of added lines is zipped positionally,
    /// so the two sides stay aligned and the shorter run is padded with blanks.
    private static void PairAdjacent(List<DiffLine> rows)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Status != LineStatus.Removed) continue;
            int remStart = i;
            while (i < rows.Count && rows[i].Status == LineStatus.Removed) i++;
            int addStart = i;
            int addEnd = addStart;
            while (addEnd < rows.Count && rows[addEnd].Status == LineStatus.Added) addEnd++;
            if (addEnd == addStart) continue;

            int remCount = addStart - remStart;
            int addCount = addEnd - addStart;
            int pairs = Math.Min(remCount, addCount);
            var replacements = new List<DiffLine>();
            for (int k = 0; k < pairs; k++)
            {
                var left = rows[remStart + k];
                var right = rows[addStart + k];
                var similar = Similarity(left.SourceText ?? "", right.TargetText ?? "") >= 0.4;
                var (sh, th) = similar
                    ? WordDiff.Highlight(left.SourceText ?? "", right.TargetText ?? "")
                    : (System.Net.WebUtility.HtmlEncode(left.SourceText ?? ""), System.Net.WebUtility.HtmlEncode(right.TargetText ?? ""));
                replacements.Add(new DiffLine
                {
                    SourceLine = left.SourceLine,
                    TargetLine = right.TargetLine,
                    SourceText = left.SourceText,
                    TargetText = right.TargetText,
                    Status = LineStatus.Changed,
                    SourceHighlight = sh,
                    TargetHighlight = th
                });
            }
            for (int k = pairs; k < remCount; k++)
                replacements.Add(new DiffLine { SourceLine = rows[remStart + k].SourceLine, SourceText = rows[remStart + k].SourceText, Status = LineStatus.Removed });
            for (int k = pairs; k < addCount; k++)
                replacements.Add(new DiffLine { TargetLine = rows[addStart + k].TargetLine, TargetText = rows[addStart + k].TargetText, Status = LineStatus.Added });

            rows.RemoveRange(remStart, addEnd - remStart);
            rows.InsertRange(remStart, replacements);
            i = remStart + replacements.Count - 1;
        }
    }

    /// Fraction of tokens the two lines share, used to decide whether they are the same line edited.
    private static double Similarity(string a, string b)
    {
        var ta = a.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var tb = b.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (ta.Length == 0 || tb.Length == 0) return 0;
        var set = new HashSet<string>(tb);
        int common = ta.Count(set.Contains);
        return (double)common / Math.Max(ta.Length, tb.Length);
    }

    private static List<DiffLine> Collapse(List<DiffLine> rows)
    {
        // keep every changed row, plus this many unchanged lines of context on each side
        const int context = 3;
        var keep = new bool[rows.Count];
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Status == LineStatus.Same) continue;
            for (int k = Math.Max(0, i - context); k <= Math.Min(rows.Count - 1, i + context); k++) keep[k] = true;
        }
        var outp = new List<DiffLine>();
        int gap = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            if (keep[i]) { if (gap > 0) { outp.Add(new DiffLine { IsGap = true, GapCount = gap }); gap = 0; } outp.Add(rows[i]); }
            else gap++;
        }
        if (gap > 0) outp.Add(new DiffLine { IsGap = true, GapCount = gap });
        return outp;
    }

    private static List<DiffLine> Fallback(string[] a, string[] b)
    {
        // Very large modules: compare by hash of each line and show changed regions without full alignment.
        var outp = new List<DiffLine>();
        int max = Math.Max(a.Length, b.Length);
        for (int i = 0; i < max; i++)
        {
            var sa = i < a.Length ? a[i] : null;
            var sb = i < b.Length ? b[i] : null;
            var st = sa == sb ? LineStatus.Same : sa == null ? LineStatus.Added : sb == null ? LineStatus.Removed : LineStatus.Changed;
            outp.Add(new DiffLine
            {
                SourceLine = sa == null ? null : i + 1, TargetLine = sb == null ? null : i + 1,
                SourceText = sa, TargetText = sb, Status = st
            });
        }
        return Collapse(outp);
    }
}

public static class WordDiff
{
    public static (string Source, string Target) Highlight(string a, string b)
    {
        var ta = Tokenize(a);
        var tb = Tokenize(b);
        int n = ta.Count, m = tb.Count;
        var lcs = new int[n + 1, m + 1];
        for (int i = n - 1; i >= 0; i--)
            for (int j = m - 1; j >= 0; j--)
                lcs[i, j] = ta[i] == tb[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        var sa = new HashSet<int>();
        var sb = new HashSet<int>();
        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (ta[x] == tb[y]) { x++; y++; }
            else if (lcs[x + 1, y] >= lcs[x, y + 1]) { sa.Add(x); x++; }
            else { sb.Add(y); y++; }
        }
        while (x < n) sa.Add(x++);
        while (y < m) sb.Add(y++);
        return (Render(ta, sa), Render(tb, sb));
    }

    private static List<string> Tokenize(string s)
    {
        var tokens = new List<string>();
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (char.IsLetterOrDigit(c) || c == '_')
            {
                int start = i;
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_')) i++;
                tokens.Add(s[start..i]);
            }
            else
            {
                tokens.Add(c.ToString());
                i++;
            }
        }
        return tokens;
    }

    private static string Render(List<string> tokens, HashSet<int> marked)
    {
        var sb = new System.Text.StringBuilder();
        bool open = false;
        for (int i = 0; i < tokens.Count; i++)
        {
            bool want = marked.Contains(i);
            if (want && !open) { sb.Append("<mark>"); open = true; }
            if (!want && open) { sb.Append("</mark>"); open = false; }
            sb.Append(System.Net.WebUtility.HtmlEncode(tokens[i]));
        }
        if (open) sb.Append("</mark>");
        return sb.ToString();
    }
}
