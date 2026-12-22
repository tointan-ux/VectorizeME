using System;

namespace VectorizeME.Core
{
    /// <summary>
    /// Optional pre-processing for rough sources (typically JPEGs, where chroma subsampling and DCT
    /// ringing leave coloured speckle that the segmenter then traces as real detail).
    ///
    /// Order matters: contrast first (it is per pixel), then denoise (so the median sees the contrast
    /// result), then upscale (so interpolation smooths rather than sharpening noise). Downscaling to
    /// <see cref="VectorizeOptions.MaxDimension"/> still happens afterwards.
    ///
    /// All three are off by default — they change the input, and a clean PNG should trace unchanged.
    /// </summary>
    public static class Preprocess
    {
        /// <summary>3x3 median on each colour channel. Removes isolated speckle, keeps edges sharp.</summary>
        public static ImageBuffer Median3(ImageBuffer src)
        {
            int w = src.Width, h = src.Height;
            var dst = new ImageBuffer(w, h);
            Span<byte> rs = stackalloc byte[9];
            Span<byte> gs = stackalloc byte[9];
            Span<byte> bs = stackalloc byte[9];

            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int n = 0;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int yy = y + dy;
                        if (yy < 0 || yy >= h) continue;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int xx = x + dx;
                            if (xx < 0 || xx >= w) continue;
                            int o = (yy * w + xx) * 4;
                            rs[n] = src.Pixels[o];
                            gs[n] = src.Pixels[o + 1];
                            bs[n] = src.Pixels[o + 2];
                            n++;
                        }
                    }
                    int o2 = (y * w + x) * 4;
                    dst.Pixels[o2] = Median(rs[..n]);
                    dst.Pixels[o2 + 1] = Median(gs[..n]);
                    dst.Pixels[o2 + 2] = Median(bs[..n]);
                    dst.Pixels[o2 + 3] = src.Pixels[o2 + 3];
                }
            }
            return dst;
        }

        static byte Median(Span<byte> v)
        {
            // Insertion sort: nine elements, no allocation, faster than a general sort here.
            for (int i = 1; i < v.Length; i++)
            {
                byte key = v[i];
                int j = i - 1;
                while (j >= 0 && v[j] > key) { v[j + 1] = v[j]; j--; }
                v[j + 1] = key;
            }
            return v[v.Length / 2];
        }

        /// <summary>Bilinear 2x upscale, so the tracer can place curve nodes on a finer grid.</summary>
        public static ImageBuffer Upscale2x(ImageBuffer src)
        {
            int w = src.Width, h = src.Height;
            int nw = w * 2, nh = h * 2;
            var dst = new ImageBuffer(nw, nh);

            for (int y = 0; y < nh; y++)
            {
                // half-pixel centres, so the upscale stays registered with the source
                double sy = (y + 0.5) / 2.0 - 0.5;
                int y0 = (int)Math.Floor(sy);
                double fy = sy - y0;
                int ya = Math.Clamp(y0, 0, h - 1), yb = Math.Clamp(y0 + 1, 0, h - 1);

                for (int x = 0; x < nw; x++)
                {
                    double sx = (x + 0.5) / 2.0 - 0.5;
                    int x0 = (int)Math.Floor(sx);
                    double fx = sx - x0;
                    int xa = Math.Clamp(x0, 0, w - 1), xb = Math.Clamp(x0 + 1, 0, w - 1);

                    int o = (y * nw + x) * 4;
                    for (int c = 0; c < 4; c++)
                    {
                        double v00 = src.Pixels[(ya * w + xa) * 4 + c];
                        double v10 = src.Pixels[(ya * w + xb) * 4 + c];
                        double v01 = src.Pixels[(yb * w + xa) * 4 + c];
                        double v11 = src.Pixels[(yb * w + xb) * 4 + c];
                        double top = v00 + (v10 - v00) * fx;
                        double bot = v01 + (v11 - v01) * fx;
                        dst.Pixels[o + c] = (byte)Math.Clamp(Math.Round(top + (bot - top) * fy), 0, 255);
                    }
                }
            }
            return dst;
        }

        /// <summary>Contrast about mid-grey. 1.0 is a no-op; &gt;1 separates a washed-out logo from its paper.</summary>
        public static ImageBuffer Contrast(ImageBuffer src, double gain)
        {
            if (Math.Abs(gain - 1.0) < 1e-6) return src;
            var dst = new ImageBuffer(src.Width, src.Height);
            var lut = new byte[256];
            for (int i = 0; i < 256; i++)
                lut[i] = (byte)Math.Clamp(Math.Round((i - 128) * gain + 128), 0, 255);

            for (int i = 0; i < src.Pixels.Length; i += 4)
            {
                dst.Pixels[i] = lut[src.Pixels[i]];
                dst.Pixels[i + 1] = lut[src.Pixels[i + 1]];
                dst.Pixels[i + 2] = lut[src.Pixels[i + 2]];
                dst.Pixels[i + 3] = src.Pixels[i + 3];      // alpha is not a colour
            }
            return dst;
        }
    }
}
