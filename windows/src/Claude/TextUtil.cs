// Text helpers ported 1:1 from ClaudeBridge.swift (fold / unescape / clip / oneLine) plus the
// Swift String.split semantics the command parser depends on.
using System.Globalization;
using System.Text;

namespace CardputerRemote.Claude;

public static class TextUtil
{
    /// ASCII for the Cardputer's bitmap fonts, keeping newlines (Swift `fold`).
    public static string Fold(string s)
    {
        var o = new StringBuilder(s.Length);
        foreach (var r in s.EnumerateRunes())
        {
            int v = r.Value;
            switch (v)
            {
                case 10: o.Append('\n'); continue;
                case 9: o.Append("  "); continue;
                case 13: case 1: continue;
                case 0x2018: case 0x2019: case 0x2032: o.Append('\''); continue;
                case 0x201C: case 0x201D: case 0x2033: o.Append('"'); continue;
                case 0x2013: case 0x2014: case 0x2212: case 0x2500: o.Append('-'); continue;
                case 0x2026: o.Append("..."); continue;
                case 0x00A0: case 0x202F: case 0x2009: case 0x2007: case 0x200B: o.Append(' '); continue;
                case 0x2022: case 0x00B7: case 0x25CF: case 0x25E6: o.Append('*'); continue;
                case 0x2192: case 0x27F6: o.Append("->"); continue;
                case 0x2190: o.Append("<-"); continue;
                case 0x21D2: o.Append("=>"); continue;
                case 0x2264: o.Append("<="); continue;
                case 0x2265: o.Append(">="); continue;
                case 0x2260: o.Append("!="); continue;
                case 0x00D7: o.Append('x'); continue;
                case 0x2713: case 0x2714: case 0x2705: o.Append("[x]"); continue;
                case 0x2717: case 0x274C: o.Append("[ ]"); continue;
                case 0x00B0: o.Append("deg"); continue;
                case 0x20AC: o.Append("EUR"); continue;
                case 0x00A3: o.Append("GBP"); continue;
            }
            if (v >= 32 && v < 127) { o.Append((char)v); continue; }
            if (v >= 0xC0 && v <= 0x17F)
            {
                var d = r.ToString().Normalize(NormalizationForm.FormD);
                o.Append(d.Length > 0 && d[0] < 128 ? d[0] : '?');
                continue;
            }
            if (Rune.IsWhiteSpace(r)) o.Append(' ');
            else if (IsEmojiLike(v)) { }
            else o.Append('?');
        }
        return o.ToString();
    }

    // Swift uses Unicode.Scalar.Properties.isEmojiPresentation; .NET has no such property, so this is
    // the BMP part of Emoji_Presentation plus the ranges the Swift code lists explicitly.
    private static readonly (int, int)[] EmojiBmp =
    {
        (0x231A, 0x231B), (0x23E9, 0x23EC), (0x23F0, 0x23F0), (0x23F3, 0x23F3), (0x25FD, 0x25FE), (0x2614, 0x2615),
        (0x2648, 0x2653), (0x267F, 0x267F), (0x2693, 0x2693), (0x26A1, 0x26A1), (0x26AA, 0x26AB), (0x26BD, 0x26BE),
        (0x26C4, 0x26C5), (0x26CE, 0x26CE), (0x26D4, 0x26D4), (0x26EA, 0x26EA), (0x26F2, 0x26F3), (0x26F5, 0x26F5),
        (0x26FA, 0x26FA), (0x26FD, 0x26FD), (0x270A, 0x270B), (0x2728, 0x2728), (0x274E, 0x274E), (0x2753, 0x2755),
        (0x2757, 0x2757), (0x2795, 0x2797), (0x27B0, 0x27B0), (0x27BF, 0x27BF), (0x2B1B, 0x2B1C), (0x2B50, 0x2B50),
        (0x2B55, 0x2B55),
    };
    private static bool IsEmojiLike(int v)
    {
        if (v >= 0x1F000 && v <= 0x1FAFF) return true;
        if (v >= 0xFE00 && v <= 0xFE0F) return true;
        if (v == 0x200D) return true;
        foreach (var (a, b) in EmojiBmp) if (v >= a && v <= b) return true;
        return false;
    }

    /// Cardputer escapes: "\\n" = newline, "\\\\" = backslash (single pass).
    public static string Unescape(string s)
    {
        var o = new StringBuilder(s.Length);
        bool esc = false;
        foreach (var c in s)
        {
            if (esc) { o.Append(c == 'n' ? '\n' : c); esc = false; }
            else if (c == '\\') esc = true;
            else o.Append(c);
        }
        return o.ToString();
    }

    /// Length in Swift Characters (grapheme clusters).
    public static int Count(string s) => new StringInfo(s).LengthInTextElements;

    /// First n Characters (grapheme clusters).
    public static string Prefix(string s, int n)
    {
        if (n <= 0) return "";
        if (s.Length <= n) return s; // fast path: UTF-16 length >= grapheme count
        var si = new StringInfo(s);
        return si.LengthInTextElements <= n ? s : si.SubstringByTextElements(0, n);
    }

    /// Keeps the end (for paths: the folder name matters most).
    public static string TailClip(string s, int n) => s.Length <= n ? s : "..." + s.Substring(s.Length - (n - 3));

    public static string Clip(string s, int n)
    {
        if (s.Length <= n) return s;
        var si = new StringInfo(s);
        return si.LengthInTextElements > n ? si.SubstringByTextElements(0, Math.Max(0, n - 3)) + "..." : s;
    }

    private static bool IsNewlineChar(char c) => c is '\n' or '\r' or '\u000B' or '\u000C' or '\u0085' or '\u2028' or '\u2029';
    private static bool IsHWhitespace(char c) => c != '\n' && !IsNewlineChar(c) && char.IsWhiteSpace(c);

    /// Lines split on any newline (Swift `split(whereSeparator: \.isNewline)`), empty lines dropped.
    public static List<string> Lines(string s)
    {
        var o = new List<string>();
        int start = 0;
        for (int i = 0; i <= s.Length; i++)
        {
            if (i == s.Length || IsNewlineChar(s[i]))
            {
                if (i > start) o.Add(s.Substring(start, i - start));
                start = i + 1;
            }
        }
        return o;
    }

    /// Swift `s.split(separator: "\n").count`: "\r\n" is one Character there, so it is not a separator.
    public static int LineCount(string s)
    {
        int n = 0, start = 0;
        for (int i = 0; i <= s.Length; i++)
        {
            bool sep = i < s.Length && s[i] == '\n' && !(i > 0 && s[i - 1] == '\r');
            if (i == s.Length || sep) { if (i > start) n++; start = i + 1; }
        }
        return n;
    }

    public static string OneLine(string s)
    {
        var l = Lines(s);
        return l.Count == 0 ? "" : TrimH(l[0]);
    }

    /// Trim spaces/tabs (Swift .whitespaces, i.e. not newlines).
    public static string TrimH(string s)
    {
        int a = 0, b = s.Length;
        while (a < b && IsHWhitespace(s[a])) a++;
        while (b > a && IsHWhitespace(s[b - 1])) b--;
        return s.Substring(a, b - a);
    }

    /// Swift `args.split(separator: " ", omittingEmptySubsequences: true)`.
    public static List<string> Words(string s) => s.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();

    /// Swift `args.split(separator: " ", maxSplits: i, omittingEmptySubsequences: true)` and take the part
    /// after the i-th split (the raw remainder, possibly with leading spaces), or "".
    public static string Rest(string s, int i)
    {
        var parts = new List<string>();
        int start = 0, splits = 0;
        for (int k = 0; k < s.Length; k++)
        {
            if (splits == i) break;
            if (s[k] != ' ') continue;
            if (k > start) { parts.Add(s.Substring(start, k - start)); splits++; }
            start = k + 1;
        }
        if (start < s.Length) parts.Add(s.Substring(start));
        else if (splits < i && start < s.Length) parts.Add(s.Substring(start));
        return parts.Count > i ? parts[^1] : "";
    }

    /// Like Finder's localizedStandardCompare: case-insensitive, digit runs compared by value.
    public static int NaturalCompare(string? a, string? b)
    {
        a ??= ""; b ??= "";
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
            {
                int si = i, sj = j;
                while (i < a.Length && char.IsDigit(a[i])) i++;
                while (j < b.Length && char.IsDigit(b[j])) j++;
                var na = a.Substring(si, i - si).TrimStart('0'); var nb = b.Substring(sj, j - sj).TrimStart('0');
                if (na.Length != nb.Length) return na.Length.CompareTo(nb.Length);
                int c = string.CompareOrdinal(na, nb);
                if (c != 0) return c;
            }
            else
            {
                int c = string.Compare(a[i].ToString(), b[j].ToString(), CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace);
                if (c != 0) return c;
                i++; j++;
            }
        }
        int r = (a.Length - i).CompareTo(b.Length - j);
        return r != 0 ? r : string.CompareOrdinal(a, b);
    }
}
