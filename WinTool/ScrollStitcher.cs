// 长截图拼接器，移植自 Stackshot 的 Stitcher：
// https://github.com/rubenitx/stackshot/blob/main/src/Capture/ScrollCapture.cs
//
// MIT License
// Copyright (c) 2026 Rubén Martínez (@rubenitx)
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using System;
using System.Collections.Generic;

namespace WinTool;

/// <summary>
/// 把滚动区域的连续帧拼成长图。逐行哈希投票求偏移，整段重叠确认；
/// 顶部页眉和底部页脚等静止行不重复；整行对不上时用逐行亮度曲线容忍亚像素/平滑滚动；
/// 悬浮元素（聊天按钮、回到顶部等）按 8px 单元格识别，之后用后续帧露出的内容覆盖。
/// </summary>
internal sealed class ScrollStitcher
{
    public enum Result { First, Same, Added, Lost, Full, Up }

    const int UpShift = -2;   // BestShift：内容下移（向上滚动）
    const int Bins = 32;      // 容忍匹配的每行亮度分段数
    const int Cell = 8;       // 悬浮元素的单元格边长

    readonly int w, h, hashW, maxRows, bins, cw, ch;
    readonly List<int[]> rows = new List<int[]>();
    readonly List<int> src = new List<int>();             // 拼接行对应的来源帧行号
    readonly HashSet<long> cleaned = new HashSet<long>(); // 已从悬浮元素下方重绘的单元格
    readonly byte[] still;                                // 每个单元格：页面滚动时它原地不动的次数
    int[]? prev;
    ulong[]? prevHash;
    bool[]? prevFlat;
    float[]? prevFeat, curFeat;
    int[]? curFeatOf;
    volatile int height;

    public ScrollStitcher(int width, int height, int ignoreRight, int maxRows)
    {
        w = width;
        h = height;
        hashW = Math.Max(1, width - Math.Max(0, ignoreRight));
        this.maxRows = Math.Max(height, maxRows);
        bins = Math.Min(Bins, hashW);
        cw = (w + Cell - 1) / Cell;
        ch = (h + Cell - 1) / Cell;
        still = new byte[cw * ch];
    }

    bool Floating(int cx, int cy) => still[cy * cw + cx] >= 2;

    public int Height => height;
    public int Width => w;
    public bool IsFull => height >= maxRows;

    /// <summary>
    /// 添加一帧（自上而下的像素，w × h）。返回可复用的缓冲区：若 px 未被保留则返回 px，否则返回上一帧。
    /// </summary>
    public int[]? Add(int[] px, out Result result, out int added)
    {
        added = 0;
        curFeat = null;
        curFeatOf = null;
        ulong[] hs = new ulong[h];
        bool[] flat = new bool[h];
        HashRows(px, hs, flat);
        if (prev == null)
        {
            for (int y = 0; y < h; y++) { rows.Add(Row(px, y)); src.Add(y); }
            height = rows.Count;
            Keep(px, hs, flat);
            added = h;
            result = Result.First;
            return null;
        }

        // 原地未变的行：顶部页眉、底部页脚。
        int top = 0;
        while (top < h && hs[top] == prevHash![top]) top++;
        if (top == h) { result = Result.Same; return px; }
        int bot = 0;
        while (bot < h - top && hs[h - 1 - bot] == prevHash![h - 1 - bot]) bot++;

        int d = BestShift(hs, flat, top, h - bot);
        bool tolerant = false;
        if (d == UpShift) { result = h - top - bot < h / 6 ? Result.Same : Result.Up; return px; }
        if (d < 0)
        {
            // 小块变化（闪烁光标、视频）不算滚动。
            if (h - top - bot < h / 6) { result = Result.Same; return px; }
            d = Tolerant(px, flat, top, h - bot);
            if (d < 0) { result = Result.Lost; return px; }
            tolerant = true;
        }
        if (d == 0) { result = Result.Same; return px; }
        // 亚像素滚动的整数行余数留到下一帧，避免每帧丢一点慢慢变短。
        if (tolerant) carry = carryNext;
        if (IsFull) { result = Result.Full; return px; }

        int n = Math.Min(d, maxRows - rows.Count);
        List<int[]> fresh = new List<int[]>(n);
        List<int> from = new List<int>(n);
        for (int y = h - bot - d; y < h - bot - d + n; y++) { fresh.Add(Row(px, y)); from.Add(y); }
        lock (rows)
        {
            rows.InsertRange(rows.Count - bot, fresh);
            src.InsertRange(src.Count - bot, from);
            if (n == d)
            {
                LearnFloats(px, d, top, h - bot);
                Uncover(px, top, h - bot, bot);
            }
        }
        height = rows.Count;
        added = n;
        result = IsFull ? Result.Full : Result.Added;
        int[] old = prev;
        Keep(px, hs, flat);
        return old;
    }

    void Keep(int[] px, ulong[] hs, bool[] flat)
    {
        prev = px;
        prevHash = hs;
        prevFlat = flat;
        prevFeat = curFeatOf == px ? curFeat : null;
        curFeat = null;
        curFeatOf = null;
    }

    // 重叠区逐单元格：页面滚了 d 行，但该格像素原地不动且本来应当变化，视为悬浮元素；连续两帧确认。
    void LearnFloats(int[] px, int d, int from, int to)
    {
        for (int cy = from / Cell; cy * Cell < to - d && cy < ch; cy++)
        {
            for (int cx = 0; cx < cw; cx++)
            {
                int informative = 0, stayed = 0, samples = 0;
                for (int y = Math.Max(from, cy * Cell); y < Math.Min(to - d, cy * Cell + Cell); y++)
                {
                    int o = y * w, os = (y + d) * w;
                    for (int x = cx * Cell; x < Math.Min(w, cx * Cell + Cell); x++)
                    {
                        samples++;
                        int now = px[o + x] & 0xFFFFFF, same = prev![o + x] & 0xFFFFFF, moved = prev[os + x] & 0xFFFFFF;
                        if (same == moved) continue; // 纯色区域无参考价值
                        informative++;
                        if (now == same) stayed++;
                    }
                }
                int k = cy * cw + cx;
                if (samples == 0 || informative * 5 < samples) continue;
                if (stayed * 2 >= informative) { if (still[k] < 10) still[k]++; }
                else still[k] = 0;
            }
        }
    }

    // 之前在悬浮单元格下方拼进来的行，用当前帧里露出同一内容的区域重绘；邻近单元格一并处理避免边缘残留。
    void Uncover(int[] px, int from, int to, int bot)
    {
        bool[] near = new bool[cw * ch];
        bool any = false;
        for (int cy = 0; cy < ch; cy++)
            for (int cx = 0; cx < cw; cx++)
            {
                if (!Floating(cx, cy)) continue;
                any = true;
                for (int ny2 = Math.Max(0, cy - 1); ny2 <= Math.Min(ch - 1, cy + 1); ny2++)
                    for (int nx = Math.Max(0, cx - 1); nx <= Math.Min(cw - 1, cx + 1); nx++) near[ny2 * cw + nx] = true;
            }
        if (!any) return;
        int offset = rows.Count - h;
        for (int i = from; i < to; i++)
        {
            int c = offset + i;
            if (c < 0 || c >= rows.Count - bot) continue;
            int sy = src[c] / Cell, ny = i / Cell;
            if (sy >= ch) continue;
            for (int cx = 0; cx < cw; cx++)
            {
                if (!near[sy * cw + cx] || near[ny * cw + cx]) continue;
                long key = (long)c * cw + cx;
                if (cleaned.Contains(key)) continue;
                int[] r = rows[c];
                int o = i * w;
                for (int x = cx * Cell; x < Math.Min(w, cx * Cell + Cell); x++) r[x] = px[o + x] | unchecked((int)0xFF000000);
                cleaned.Add(key);
            }
        }
    }

    // 精确匹配失败时的退路：比较每行亮度曲线，取明显且唯一最优的偏移；重复图案拒绝猜测。
    // 平滑滚动和显示缩放会让页面移动小数行，额外尝试 1/5、2/5 行插值，结果取最近的整行。
    int Tolerant(int[] px, bool[] flat, int from, int to)
    {
        int n = to - from;
        if (n < 32) return -1;
        if (prevFeat == null) prevFeat = Features(prev!);
        curFeat = Features(px);
        curFeatOf = px;
        int maxD = n - Math.Max(24, n / 8), step = n > 600 ? 2 : 1;
        const int Subs = 5;
        float[] cf = curFeat, pf = prevFeat;
        Func<int, int, double> errAt = delegate (int d, int s)
        {
            bool onPrev = s < Subs;
            double f = (onPrev ? s : s - Subs + 1) / (double)Subs, sum = 0;
            int considered = 0;
            for (int i = from; i < to - d; i += step)
            {
                if (flat[i] && prevFlat![i + d]) continue;
                int a0 = i * bins, a1 = Math.Min(h - 1, i + 1) * bins, b0 = (i + d) * bins, b1 = Math.Min(h - 1, i + d + 1) * bins;
                double e = 0;
                if (f == 0) for (int k = 0; k < bins; k++) e += Math.Abs(cf[a0 + k] - pf[b0 + k]);
                else if (onPrev) for (int k = 0; k < bins; k++) e += Math.Abs(cf[a0 + k] - (pf[b0 + k] * (1 - f) + pf[b1 + k] * f));
                else for (int k = 0; k < bins; k++) e += Math.Abs(cf[a0 + k] * (1 - f) + cf[a1 + k] * f - pf[b0 + k]);
                sum += e / bins;
                considered++;
            }
            return considered >= 16 ? sum / considered : double.MaxValue;
        };
        double[] err = new double[maxD + 1], shift = new double[maxD + 1];
        for (int d = 0; d <= maxD; d++) { err[d] = errAt(d, 0); shift[d] = d; }
        List<int> near = new List<int>();
        for (int pick = 0; pick < 3; pick++)
        {
            int c = -1;
            for (int d = 0; d <= maxD; d++)
                if (err[d] != double.MaxValue && !near.Contains(d) && (c < 0 || err[d] < err[c])) c = d;
            if (c < 0) break;
            near.Add(c);
        }
        foreach (int c in near.ToArray())
            for (int d = Math.Max(0, c - 1); d <= Math.Min(maxD, c + 1); d++)
                for (int s = 1; s < 2 * Subs - 1; s++)
                {
                    double es = errAt(d, s);
                    if (es < err[d]) { err[d] = es; shift[d] = s < Subs ? d + s / (double)Subs : d - (s - Subs + 1) / (double)Subs; }
                }
        int best = -1, counted = 0;
        double bestErr = double.MaxValue, total = 0;
        for (int d = 0; d <= maxD; d++)
        {
            if (err[d] == double.MaxValue) continue;
            total += err[d];
            counted++;
            if (err[d] < bestErr) { bestErr = err[d]; best = d; }
        }
        if (best < 0 || counted < 8) return -1;
        if (bestErr > 20 || bestErr > total / counted * 0.3) return -1;
        for (int d = 0; d <= maxD; d++)
            if (Math.Abs(d - best) > 2 && err[d] < bestErr * 1.5 + 1) return -1;
        double want = shift[best] + carry;
        int whole = Math.Max(0, (int)Math.Round(want, MidpointRounding.AwayFromZero));
        carryNext = Math.Max(-0.5, Math.Min(0.5, want - whole));
        return whole;
    }

    double carry, carryNext;

    float[] Features(int[] px)
    {
        float[] f = new float[h * bins];
        for (int y = 0; y < h; y++)
        {
            int o = y * w;
            for (int b = 0; b < bins; b++)
            {
                int x0 = b * hashW / bins, x1 = (b + 1) * hashW / bins, sum = 0;
                for (int x = x0; x < x1; x++)
                {
                    int p = px[o + x];
                    sum += ((p >> 16) & 255) * 3 + ((p >> 8) & 255) * 6 + (p & 255);
                }
                f[y * bins + b] = sum / (10f * Math.Max(1, x1 - x0));
            }
        }
        return f;
    }

    int[] Row(int[] px, int y)
    {
        int[] r = new int[w];
        Array.Copy(px, y * w, r, 0, w);
        for (int x = 0; x < w; x++) r[x] |= unchecked((int)0xFF000000);
        return r;
    }

    void HashRows(int[] px, ulong[] hs, bool[] flat)
    {
        for (int y = 0; y < h; y++)
        {
            int o = y * w, first = px[o] & 0xFFFFFF;
            ulong hash = 14695981039346656037UL;
            bool same = true;
            for (int x = 0; x < hashW; x++)
            {
                int p = px[o + x] & 0xFFFFFF;
                if (p != first) same = false;
                hash = (hash ^ (uint)p) * 1099511628211UL;
            }
            hs[y] = hash;
            flat[y] = same;
        }
    }

    // [from, to) 内上一帧到当前帧的向下偏移：>0 向下滚动，0 静止，-1 不可靠。
    int BestShift(ulong[] hs, bool[] flat, int from, int to)
    {
        Dictionary<ulong, int> before = UniqueRows(prevHash!, prevFlat!, from, to);
        Dictionary<ulong, int> now = UniqueRows(hs, flat, from, to);
        Dictionary<int, int> votes = new Dictionary<int, int>();
        foreach (KeyValuePair<ulong, int> kv in now)
        {
            int j;
            if (kv.Value < 0 || !before.TryGetValue(kv.Key, out j) || j < 0) continue;
            int d = j - kv.Value, v;
            votes.TryGetValue(d, out v);
            votes[d] = v + 1;
        }
        int best = 0, bestVotes = 0;
        foreach (KeyValuePair<int, int> kv in votes)
        {
            if (kv.Value > bestVotes || (kv.Value == bestVotes && kv.Key == 0)) { best = kv.Key; bestVotes = kv.Value; }
        }
        if (bestVotes < 3) return Scan(hs, flat, from, to);
        if (best == 0) return 0;
        if (best < 0) return UpShift;

        // 确认：重叠区里几乎所有非纯色行都要对得上。
        int considered = 0, matched = 0;
        for (int i = from; i < to - best; i++)
        {
            if (flat[i] && prevFlat![i + best]) continue;
            considered++;
            if (hs[i] == prevHash![i + best]) matched++;
        }
        if (considered < 4 || matched < considered * 0.8) return -1;
        return best;
    }

    // 投票唯一行太少时的退路：取重叠区匹配率最高且明显够好的偏移。
    int Scan(ulong[] hs, bool[] flat, int from, int to)
    {
        int best = -1;
        double bestScore = 0.9;
        for (int d = 1; d < to - from - 8; d++)
        {
            int considered = 0, matched = 0;
            for (int i = from; i < to - d; i++)
            {
                if (flat[i] && prevFlat![i + d]) continue;
                considered++;
                if (hs[i] == prevHash![i + d]) matched++;
            }
            if (considered < 8) continue;
            double sc = (double)matched / considered;
            if (sc > bestScore) { bestScore = sc; best = d; }
        }
        return best;
    }

    // 非纯色且只出现一次的行 -> 行号（重复出现的行无法定位）。
    static Dictionary<ulong, int> UniqueRows(ulong[] hs, bool[] flat, int from, int to)
    {
        Dictionary<ulong, int> d = new Dictionary<ulong, int>();
        for (int i = from; i < to; i++)
        {
            if (flat[i]) continue;
            if (d.ContainsKey(hs[i])) d[hs[i]] = -1;
            else d[hs[i]] = i;
        }
        return d;
    }

    /// <summary>已拼接内容的缩略图，适配 maxW × maxH；还没内容时返回 null。可在任意线程调用。</summary>
    public int[]? Thumb(int maxW, int maxH, out int tw, out int th)
    {
        tw = th = 0;
        lock (rows)
        {
            int n = rows.Count;
            if (n == 0 || maxW < 1 || maxH < 1) return null;
            double k = Math.Min(1.0, Math.Min((double)maxW / w, (double)maxH / n));
            tw = Math.Max(1, (int)(w * k));
            th = Math.Max(1, (int)(n * k));
            int[] t = new int[tw * th];
            double step = 1 / k;
            for (int y = 0; y < th; y++)
            {
                for (int x = 0; x < tw; x++)
                {
                    int r = 0, g = 0, b = 0, count = 0;
                    for (int sy = 0; sy < 3; sy++)
                    {
                        int[] row = rows[Math.Min(n - 1, (int)((y + (sy + 0.5) / 3) * step))];
                        if (row == null) return null;
                        for (int sx = 0; sx < 3; sx++)
                        {
                            int p = row[Math.Min(w - 1, (int)((x + (sx + 0.5) / 3) * step))];
                            r += (p >> 16) & 255; g += (p >> 8) & 255; b += p & 255;
                            count++;
                        }
                    }
                    t[y * tw + x] = unchecked((int)0xFF000000) | (r / count << 16) | (g / count << 8) | (b / count);
                }
            }
            return t;
        }
    }

    /// <summary>取出完整拼接结果（自上而下的像素数组），并释放已拼接的行。</summary>
    public int[] ComposePixels(out int width, out int heightOut)
    {
        int[] all;
        lock (rows)
        {
            width = w;
            heightOut = Math.Max(1, rows.Count);
            all = new int[width * heightOut];
            for (int y = 0; y < rows.Count; y++)
            {
                Buffer.BlockCopy(rows[y], 0, all, y * w * 4, w * 4);
                rows[y] = null!; // 边拷边释放，降低峰值内存
            }
            rows.Clear();
            src.Clear();
            cleaned.Clear();
        }
        return all;
    }
}
