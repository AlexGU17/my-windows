using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using HOrchestra.Core;

namespace HOrchestra.Hods
{
    public sealed class DiffLine { public char Kind; public string Text; public int OldNo, NewNo; }

    public sealed class Hunk
    {
        public int OldStart, OldCount, NewStart, NewCount;
        public List<DiffLine> Lines = new List<DiffLine>();
        public bool Accepted = true;
        public string Header => "@@ -" + OldStart + "," + OldCount + " +" + NewStart + "," + NewCount + " @@";
    }

    public static class Diff
    {
        public static List<string> Split(string s)
        {
            if (string.IsNullOrEmpty(s)) return new List<string>();
            var l = TextFile.Lf(s).Split('\n').ToList();
            // Хвостовой "" сохраняет сведения о последнем переводе строки.
            return l;
        }

        /// <summary>Построчное сравнение (Майерс, O(ND)); при очень больших различиях середина заменяется целиком.</summary>
        public static List<DiffLine> Lines(string oldText, string newText, int maxD = 4000)
        {
            var a = Split(oldText); var b = Split(newText);
            int pre = 0; while (pre < a.Count && pre < b.Count && a[pre] == b[pre]) pre++;
            int suf = 0; while (suf < a.Count - pre && suf < b.Count - pre && a[a.Count - 1 - suf] == b[b.Count - 1 - suf]) suf++;
            var ops = new List<DiffLine>();
            for (int i = 0; i < pre; i++) ops.Add(new DiffLine { Kind = ' ', Text = a[i] });
            Middle(a.GetRange(pre, a.Count - pre - suf), b.GetRange(pre, b.Count - pre - suf), ops, maxD);
            for (int i = a.Count - suf; i < a.Count; i++) ops.Add(new DiffLine { Kind = ' ', Text = a[i] });
            int o = 1, n = 1;
            foreach (var x in ops) { if (x.Kind != '+') x.OldNo = o++; if (x.Kind != '-') x.NewNo = n++; }
            return ops;
        }

        private static void Middle(List<string> a, List<string> b, List<DiffLine> ops, int maxD)
        {
            int n = a.Count, m = b.Count, lim = Math.Min(n + m, maxD);
            var trace = new List<int[]>(); int off = lim + 1; var v = new int[2 * lim + 3]; bool found = n + m == 0;
            for (int d = 0; d <= lim && !found; d++)
            {
                // сохраняется только рабочий диапазон диагоналей
                var snap = new int[2 * d + 3]; Array.Copy(v, off - d - 1, snap, 0, 2 * d + 3); trace.Add(snap);
                for (int k = -d; k <= d; k += 2)
                {
                    int x = k == -d || (k != d && v[off + k - 1] < v[off + k + 1]) ? v[off + k + 1] : v[off + k - 1] + 1;
                    int y = x - k;
                    while (x < n && y < m && a[x] == b[y]) { x++; y++; }
                    v[off + k] = x;
                    if (x >= n && y >= m) { found = true; break; }
                }
            }
            if (!found)
            {
                ops.AddRange(a.Select(s => new DiffLine { Kind = '-', Text = s })); ops.AddRange(b.Select(s => new DiffLine { Kind = '+', Text = s })); return;
            }
            var rev = new List<DiffLine>(); int cx = n, cy = m;
            for (int d = trace.Count - 1; d >= 0; d--)
            {
                var s = trace[d]; int o = d + 1, k = cx - cy;
                int pk = k == -d || (k != d && s[o + k - 1] < s[o + k + 1]) ? k + 1 : k - 1;
                int px = d == 0 ? 0 : s[o + pk], py = d == 0 ? 0 : px - pk;
                while (cx > px && cy > py) { rev.Add(new DiffLine { Kind = ' ', Text = a[--cx] }); cy--; }
                if (d == 0) break;
                if (cx == px) rev.Add(new DiffLine { Kind = '+', Text = b[--cy] }); else rev.Add(new DiffLine { Kind = '-', Text = a[--cx] });
            }
            rev.Reverse(); ops.AddRange(rev);
        }

        public static List<Hunk> Hunks(string oldText, string newText, int context = 3)
        {
            var ops = Lines(oldText, newText); var res = new List<Hunk>(); int i = 0;
            while (i < ops.Count)
            {
                while (i < ops.Count && ops[i].Kind == ' ') i++;
                if (i >= ops.Count) break;
                int start = Math.Max(0, i - context), end = i;
                for (int j = i, gap = 0; j < ops.Count; j++)
                {
                    if (ops[j].Kind != ' ') { end = j; gap = 0; } else if (++gap > context * 2) break;
                }
                int stop = Math.Min(ops.Count, end + context + 1);
                var h = new Hunk { Lines = ops.GetRange(start, stop - start) };
                h.OldCount = h.Lines.Count(x => x.Kind != '+'); h.NewCount = h.Lines.Count(x => x.Kind != '-');
                h.OldStart = h.Lines.FirstOrDefault(x => x.OldNo > 0)?.OldNo ?? 0; h.NewStart = h.Lines.FirstOrDefault(x => x.NewNo > 0)?.NewNo ?? 0;
                res.Add(h); i = stop;
            }
            return res;
        }

        /// <summary>Собирает текст только из принятых фрагментов.</summary>
        public static string ApplyAccepted(string oldText, IEnumerable<Hunk> hunks)
        {
            var a = Split(oldText); var res = new List<string>(); int pos = 0;
            foreach (var h in hunks.OrderBy(x => x.OldStart).ThenBy(x => x.NewStart))
            {
                int start = h.OldCount == 0 ? h.OldStart : h.OldStart - 1;
                while (pos < start) res.Add(a[pos++]);
                foreach (var l in h.Lines)
                {
                    if (l.Kind != '+')
                    {
                        if (pos >= a.Count || a[pos] != l.Text) throw new InvalidOperationException("Фрагмент не соответствует исходному файлу, строка " + (pos + 1));
                        pos++;
                    }
                    if (h.Accepted ? l.Kind != '-' : l.Kind != '+') res.Add(l.Text);
                }
            }
            while (pos < a.Count) res.Add(a[pos++]);
            return string.Join("\n", res);
        }

        public static string Unified(string oldPath, string newPath, IEnumerable<Hunk> hunks)
        {
            var sb = new StringBuilder("--- " + (oldPath == null ? "/dev/null" : "a/" + oldPath) + "\n+++ " + (newPath == null ? "/dev/null" : "b/" + newPath) + "\n");
            foreach (var h in hunks) { sb.Append(h.Header).Append('\n'); foreach (var l in h.Lines) sb.Append(l.Kind).Append(l.Text).Append('\n'); }
            return sb.ToString();
        }
    }
}
