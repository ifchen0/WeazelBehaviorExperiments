using System;
using System.Collections.Generic;
using UnityEngine;

namespace WeazelBehaviorExperiments
{
    // Trims one hair picture to one helmet picture. Pixel arrays are top row first. Distances are in pixels of a 512 px
    // texture (the size Weazel Mode uses) and are scaled for other sizes.
    public static class HelmetHairBaker
    {
        private const float BrimOverlap = 12f; // hair starts this far up behind the helmet's lower edge
        private const float Ease = 110f;       // the squeezed hair is back to its own width this far below the brim
        private const float Inner = 0.7f;      // hair within this part of the helmet's half width is not squeezed
        private const float Flick = 21f;       // tips reaching out this much further than the hair above them flick outwards
        private const float Sliver = 7f;       // hair reaching out less than this from the helmet shows as a stray 1 px line
        private const float ClosedStub = 26f;  // the same for a whole piece of hair under a closed helmet (face side only in side pictures)
        private const float SoftEdge = 4f;     // hidden hair keeps this far from the helmet's half transparent edge

        private static readonly Dictionary<Texture2D, byte[]> helmetAlpha = new Dictionary<Texture2D, byte[]>();

        public static Texture2D Bake(Texture2D hair, Texture2D helmet, bool side, bool closed, int face, Placement placement)
        {
            int w = hair.width, h = hair.height;
            Color32[] pixels = Trim(ReadTopDown(hair), HelmetMask(helmet, w, h, placement), w, h, side, closed, face);
            var result = new Texture2D(w, h, TextureFormat.RGBA32, true)
            {
                name = hair.name + "_" + helmet.name,
                filterMode = hair.filterMode,
                wrapMode = hair.wrapMode,
                anisoLevel = hair.anisoLevel,
                mipMapBias = hair.mipMapBias,
            };
            FlipRows(pixels, w, h);
            result.SetPixels32(pixels);
            result.Apply(true, false);
            result.Compress(true);
            result.Apply(false, true);
            return result;
        }

        // True where the helmet covers that pixel of the hair picture.
        private static bool[] HelmetMask(Texture2D helmet, int w, int h, Placement p)
        {
            int hw = helmet.width, hh = helmet.height;
            if (!helmetAlpha.TryGetValue(helmet, out byte[] alpha))
            {
                Color32[] source = ReadTopDown(helmet);
                alpha = new byte[source.Length];
                for (int i = 0; i < source.Length; i++) alpha[i] = source[i].a;
                helmetAlpha[helmet] = alpha;
            }
            var mask = new bool[w * h];
            for (int y = 0; y < h; y++)
            {
                float up = (0.5f - (y + 0.5f) / h) * p.hairSize.y;
                int v = Mathf.FloorToInt((0.5f - (up - p.offset.y) / p.helmetSize.y) * hh);
                if (v < 0 || v >= hh) continue;
                for (int x = 0; x < w; x++)
                {
                    float right = ((x + 0.5f) / w - 0.5f) * p.hairSize.x;
                    int u = Mathf.FloorToInt(((right - p.offset.x) / p.helmetSize.x + 0.5f) * hw);
                    if (u >= 0 && u < hw) mask[y * w + x] = alpha[v * hw + u] > 128;
                }
            }
            return mask;
        }

        private static Color32[] Trim(Color32[] hair, bool[] mask, int w, int h, bool side, bool closed, int face)
        {
            float px = w / 512f;
            // Helmet outline: first / last covered pixel of every row and column (last is exclusive, -1 = none).
            var rowFrom = new int[h]; var rowTo = new int[h];
            var colFrom = new int[w]; var colTo = new int[w];
            for (int y = 0; y < h; y++) { rowFrom[y] = -1; rowTo[y] = -1; }
            for (int x = 0; x < w; x++) { colFrom[x] = -1; colTo[x] = -1; }
            int left = w, right = 0;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    if (!mask[y * w + x]) continue;
                    if (rowFrom[y] < 0) rowFrom[y] = x;
                    rowTo[y] = x + 1;
                    if (colFrom[x] < 0) colFrom[x] = y;
                    colTo[x] = y + 1;
                    left = Math.Min(left, x);
                    right = Math.Max(right, x + 1);
                }
            if (right <= left) return hair;

            // Brim: the lower edge of the helmet's outer sixths, whichever is higher.
            int sixth = Math.Max(1, (right - left) / 6), brimLeft = 0, brimRight = 0;
            for (int i = 0; i < sixth; i++)
            {
                brimLeft = Math.Max(brimLeft, colTo[left + i]);
                brimRight = Math.Max(brimRight, colTo[right - 1 - i]);
            }
            int brim = Mathf.Clamp(Math.Min(brimLeft, brimRight) - Mathf.RoundToInt(BrimOverlap * px), 0, h - 1);

            // From the front or back the opening goes straight down from the widest part, also on round helmets.
            int openLeft = left, openRight = right;
            if (side && rowFrom[brim] >= 0) { openLeft = rowFrom[brim]; openRight = rowTo[brim]; }

            // Hair width around the brim.
            int hairLeft = w, hairRight = 0, band = Mathf.RoundToInt(20f * px);
            for (int y = Math.Max(0, brim - band); y < Math.Min(h, brim + band); y++)
                for (int x = 0; x < w; x++)
                    if (hair[y * w + x].a > 128) { hairLeft = Math.Min(hairLeft, x); hairRight = Math.Max(hairRight, x + 1); }
            if (hairRight <= hairLeft) { hairLeft = openLeft; hairRight = openRight; }

            float center = (left + right) / 2f, inset = 4f * px;
            int mid = (int)center;
            int innerLeft = Mathf.Clamp(mid - (int)((center - openLeft) * Inner), 0, w), innerRight = Mathf.Clamp(mid + (int)((openRight - center) * Inner), innerLeft, w);
            float squeezeLeft = Squeeze(innerLeft - openLeft - inset, innerLeft - hairLeft);
            float squeezeRight = Squeeze(openRight - inset - innerRight, hairRight - innerRight);

            // From the front or back, hair that fits into the helmet where it is widest and only flicks out further down keeps
            // its shape from the row where it leaves the opening. Squeezing would turn the pointed tips into round lumps.
            int freeLeft = brim, freeRight = brim;
            if (!side)
            {
                int widestLow = 0, maxSpan = 0;
                for (int y = 0; y < brim; y++) maxSpan = Math.Max(maxSpan, rowTo[y] - rowFrom[y]);
                for (int y = 0; y < brim; y++)
                    if (rowTo[y] - rowFrom[y] >= maxSpan - 4f * px) widestLow = y;
                if (FlicksOut(widestLow, true, ref freeLeft)) squeezeLeft = 1f;
                if (FlicksOut(widestLow, false, ref freeRight)) squeezeRight = 1f;
            }

            // Above the widest row, the outline also cuts off what would show beside the helmet's ears.
            int widest = 0, widestSpan = -1;
            for (int y = 0; y < brim; y++)
                if (rowTo[y] - rowFrom[y] > widestSpan && rowFrom[y] >= 0) { widest = y; widestSpan = rowTo[y] - rowFrom[y]; }

            var result = new Color32[hair.Length];
            int edge = Mathf.RoundToInt(6f * px), top = Mathf.RoundToInt(8f * px), rowEdge = Mathf.RoundToInt(4f * px);
            for (int y = 0; y < h; y++)
            {
                if (y < brim && rowFrom[y] < 0 && y < widest) continue;
                int row = y * w;
                float t = Mathf.Clamp01((y - brim) / (Ease * px)), ease = t * t * (3f - 2f * t);
                Array.Copy(hair, row + innerLeft, result, row + innerLeft, innerRight - innerLeft);
                CopySqueezed(hair, result, row, innerLeft, -1, innerLeft, Mathf.Lerp(squeezeLeft, 1f, ease));
                CopySqueezed(hair, result, row, innerRight, 1, w - innerRight, Mathf.Lerp(squeezeRight, 1f, ease));
                if (y >= brim) continue;
                // Above the brim only hair inside the helmet's outline stays: bangs, and what a clear visor shows.
                for (int x = 0; x < w; x++)
                {
                    bool keep = x >= left + edge && x < right - edge && colFrom[x] >= 0 && y >= colFrom[x] + top;
                    if (keep && y < widest) keep = x > rowFrom[y] + rowEdge && x < rowTo[y] - rowEdge;
                    if (!keep && y < (x < mid ? freeLeft : freeRight)) result[row + x] = default;
                }
            }
            DropSlivers(result, mask, w, h, Mathf.RoundToInt(Sliver * px), Mathf.RoundToInt((closed ? ClosedStub : Sliver) * px), Mathf.RoundToInt(SoftEdge * px), face, center);
            return result;

            // 'free' becomes the row where the tips leave the opening.
            bool FlicksOut(int widestLow, bool leftSide, ref int free)
            {
                int above = Overhang(widestLow, leftSide), most = above;
                for (int y = widestLow; y < Math.Min(h, brim + 2 * band); y++) most = Math.Max(most, Overhang(y, leftSide));
                if (above == -w || above > inset || most - above < Flick * px) return false;
                while (free > widestLow && Overhang(free, leftSide) > Math.Max(0, above)) free--;
                return true;
            }

            // How far the hair reaches past the helmet's opening on one side of a row; negative while it is inside.
            int Overhang(int y, bool leftSide)
            {
                if (leftSide)
                {
                    for (int x = 0; x < mid; x++)
                        if (hair[y * w + x].a > 128) return openLeft - x;
                }
                else
                {
                    for (int x = w - 1; x >= mid; x--)
                        if (hair[y * w + x].a > 128) return x + 1 - openRight;
                }
                return -w;
            }
        }

        // Hair that barely reaches past the helmet looks like a stray line or a cut-off stub, so it is hidden: thin rims
        // along the helmet (less than 'sliver' out) and whole pieces that never get 'stub' out. In a side picture ('face' is
        // the direction the face points) only the face side uses 'stub': hair behind the neck is the back of the hairstyle,
        // not a lock cut off by the chin, so there 'sliver' is enough. Hidden hair is also cleared under the helmet's edge,
        // where it would shine through the half transparent pixels.
        private static void DropSlivers(Color32[] hair, bool[] mask, int w, int h, int sliver, int stub, int softEdge, int face, float center)
        {
            int n = w * h, head = 0, tail = 0;
            var queue = new int[n];
            // Outside = joined to the picture's border; a hole in the helmet (clear visor) is not.
            var outside = new bool[n];
            for (int x = 0; x < w; x++) { AddOutside(x); AddOutside(n - 1 - x); }
            for (int y = 0; y < h; y++) { AddOutside(y * w); AddOutside(y * w + w - 1); }
            while (head < tail)
            {
                int p = queue[head++], x = p % w;
                if (x > 0) AddOutside(p - 1);
                if (x < w - 1) AddOutside(p + 1);
                if (p >= w) AddOutside(p - w);
                if (p < n - w) AddOutside(p + w);
            }

            var start = new bool[n];
            var visible = new bool[n];
            for (int p = 0; p < n; p++)
            {
                start[p] = !outside[p];
                visible[p] = outside[p] && hair[p].a > 8;
            }
            int[] reach = Distance(null, stub - 1);
            // Pieces that get far enough out, then their hair within a short way of where it is no longer a thin rim.
            for (int p = 0; p < n; p++) start[p] = visible[p] && (reach[p] < 0 || reach[p] >= sliver && face != 0 && (p % w + 0.5f - center) * face <= 0f);
            int[] piece = Distance(visible, n);
            for (int p = 0; p < n; p++) start[p] = piece[p] >= 0 && (reach[p] < 0 || reach[p] >= sliver);
            int[] kept = Distance(visible, 2 * sliver);
            for (int p = 0; p < n; p++) start[p] = kept[p] >= 0;
            int[] nearKept = Distance(null, softEdge + 2);
            int[] depth = Distance(null, softEdge, outside);
            for (int p = 0; p < n; p++)
                if (visible[p] ? kept[p] < 0 : depth[p] >= 0 && nearKept[p] < 0) hair[p] = default;

            void AddOutside(int p)
            {
                if (outside[p] || mask[p]) return;
                outside[p] = true;
                queue[tail++] = p;
            }

            // Steps from the nearest start pixel, moving only inside 'within'; -1 where that is over 'limit' or impossible.
            int[] Distance(bool[] within, int limit, bool[] from = null)
            {
                from = from ?? start;
                var steps = new int[n];
                head = tail = 0;
                for (int p = 0; p < n; p++)
                {
                    if (!from[p]) { steps[p] = -1; continue; }
                    // A pixel with start pixels all around has nowhere to go.
                    int x = p % w;
                    if (x > 0 && !from[p - 1] || x < w - 1 && !from[p + 1] || p >= w && !from[p - w] || p < n - w && !from[p + w]) queue[tail++] = p;
                }
                while (head < tail)
                {
                    int p = queue[head++], x = p % w, next = steps[p] + 1;
                    if (next > limit) break;
                    if (x > 0) Step(p - 1, next);
                    if (x < w - 1) Step(p + 1, next);
                    if (p >= w) Step(p - w, next);
                    if (p < n - w) Step(p + w, next);
                }
                return steps;

                void Step(int q, int next)
                {
                    if (steps[q] >= 0 || within != null && !within[q]) return;
                    steps[q] = next;
                    queue[tail++] = q;
                }
            }
        }

        private static float Squeeze(float room, float hairWidth) => Mathf.Clamp(room / Mathf.Max(1f, hairWidth), 0.05f, 1f);

        // Copies the strip that starts at 'start' and runs outwards (direction -1 or 1), narrowed by 'scale' towards it.
        private static void CopySqueezed(Color32[] source, Color32[] target, int row, int start, int direction, int length, float scale)
        {
            int first = direction > 0 ? start : start - 1;
            int narrow = Mathf.RoundToInt(length * scale);
            if (narrow >= length)
            {
                for (int i = 0; i < length; i++) target[row + first + direction * i] = source[row + first + direction * i];
                return;
            }
            float step = length / (float)Math.Max(1, narrow);
            for (int i = 0; i < narrow; i++)
            {
                float from = i * step, to = Math.Min(length, from + step);
                float r = 0f, g = 0f, b = 0f, a = 0f, total = 0f;
                for (int s = (int)from; s < to; s++)
                {
                    float weight = Math.Min(to, s + 1) - Math.Max(from, s);
                    Color32 c = source[row + first + direction * s];
                    float alpha = c.a * weight;
                    r += c.r * alpha; g += c.g * alpha; b += c.b * alpha; a += alpha;
                    total += weight;
                }
                if (a > 0f) target[row + first + direction * i] = new Color32((byte)(r / a), (byte)(g / a), (byte)(b / a), (byte)(a / total));
            }
        }

        // Loaded textures are not readable from code, so copy through a render texture.
        private static Color32[] ReadTopDown(Texture2D source)
        {
            int w = source.width, h = source.height;
            RenderTexture previous = RenderTexture.active;
            RenderTexture rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32);
            Texture2D copy = null;
            try
            {
                Graphics.Blit(source, rt);
                RenderTexture.active = rt;
                copy = new Texture2D(w, h, TextureFormat.RGBA32, false);
                copy.ReadPixels(new Rect(0f, 0f, w, h), 0, 0);
                Color32[] pixels = copy.GetPixels32();
                FlipRows(pixels, w, h);
                return pixels;
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(rt);
                if (copy != null) UnityEngine.Object.Destroy(copy);
            }
        }

        private static void FlipRows(Color32[] pixels, int w, int h)
        {
            var line = new Color32[w];
            for (int y = 0; y < h / 2; y++)
            {
                Array.Copy(pixels, y * w, line, 0, w);
                Array.Copy(pixels, (h - 1 - y) * w, pixels, y * w, w);
                Array.Copy(line, 0, pixels, (h - 1 - y) * w, w);
            }
        }
    }
}
