using System;
using System.IO;

namespace VectorizeME.Core
{
    /// <summary>
    /// Uncompressed Windows BMP. Deliberately narrow: BI_RGB at 8/24/32 bpp plus BI_BITFIELDS at
    /// 32 bpp, which covers what this tool meets. Compressed BMP variants (RLE) are rejected loudly
    /// rather than guessed at.
    /// </summary>
    public static class BmpCodec
    {
        public static ImageBuffer Decode(byte[] d)
        {
            if (d.Length < 26 || d[0] != 'B' || d[1] != 'M')
                throw new InvalidDataException("not a BMP file");

            int dataOffset = I32(d, 10);
            int dibSize = I32(d, 14);
            if (dibSize < 12) throw new InvalidDataException("unsupported BMP header");

            int width = dibSize >= 40 ? I32(d, 18) : I16(d, 18);
            int height = dibSize >= 40 ? I32(d, 22) : I16(d, 20);
            int bpp = dibSize >= 40 ? I16(d, 28) : I16(d, 24);
            int compression = dibSize >= 40 ? I32(d, 30) : 0;
            int paletteEntries = dibSize >= 40 ? I32(d, 46) : 0;

            bool topDown = height < 0;
            int h = Math.Abs(height);
            if (width <= 0 || h <= 0) throw new InvalidDataException("bad BMP dimensions");

            if (compression != 0 && compression != 3)
                throw new NotSupportedException($"BMP compression {compression} is not supported (only uncompressed)");
            if (bpp != 8 && bpp != 24 && bpp != 32)
                throw new NotSupportedException($"BMP at {bpp} bpp is not supported (8, 24 or 32)");

            var img = new ImageBuffer(width, h);

            int stride = ((width * bpp + 31) / 32) * 4;
            if (dataOffset + (long)stride * h > d.Length)
                throw new InvalidDataException("truncated BMP pixel data");

            // Palette for 8 bpp: 4 bytes per entry, B G R 0.
            byte[] palR = null, palG = null, palB = null;
            if (bpp == 8)
            {
                int entries = paletteEntries > 0 ? paletteEntries : 256;
                int palStart = 14 + dibSize;
                if (palStart + entries * 4 > d.Length) throw new InvalidDataException("truncated BMP palette");
                palR = new byte[entries]; palG = new byte[entries]; palB = new byte[entries];
                for (int i = 0; i < entries; i++)
                {
                    palB[i] = d[palStart + i * 4];
                    palG[i] = d[palStart + i * 4 + 1];
                    palR[i] = d[palStart + i * 4 + 2];
                }
            }

            // Bit masks for BI_BITFIELDS (32 bpp only here). A 32-bpp BI_RGB bitmap has a *reserved*
            // fourth byte, not alpha: the spec leaves it undefined, and libjpeg-era writers put
            // anything there. Only an explicit alpha mask may create transparency.
            uint maskR = 0x00FF0000, maskG = 0x0000FF00, maskB = 0x000000FF, maskA = 0;
            if (compression == 3)
            {
                // BITMAPINFOHEADER has the masks *after* the header; BITMAPV4HEADER (108) and V5 (124)
                // carry them inside it, right after the 40-byte info header. Using 14 + dibSize for a V4
                // file reads gamma bytes as masks and turns the image into noise.
                int ms = 14 + Math.Min(dibSize, 40);
                maskR = U32(d, ms); maskG = U32(d, ms + 4); maskB = U32(d, ms + 8);
                if (dibSize >= 56) maskA = U32(d, ms + 12);
                if (maskA == 0xFFFFFFFF) maskA = 0;          // "all bits" is not a usable alpha mask
            }

            bool anyAlpha = false;
            for (int y = 0; y < h; y++)
            {
                int srcRow = dataOffset + (topDown ? y : (h - 1 - y)) * stride;
                for (int x = 0; x < width; x++)
                {
                    byte r, g, b, a = 255;
                    if (bpp == 8)
                    {
                        int idx = d[srcRow + x];
                        if (idx >= palR.Length) idx = 0;
                        r = palR[idx]; g = palG[idx]; b = palB[idx];
                    }
                    else if (bpp == 24)
                    {
                        int o = srcRow + x * 3;
                        b = d[o]; g = d[o + 1]; r = d[o + 2];
                    }
                    else
                    {
                        int o = srcRow + x * 4;
                        uint v = U32(d, o);
                        r = (byte)(((v & maskR) >> Shift(maskR)) * 255 / Math.Max(1u, maskR >> Shift(maskR)));
                        g = (byte)(((v & maskG) >> Shift(maskG)) * 255 / Math.Max(1u, maskG >> Shift(maskG)));
                        b = (byte)(((v & maskB) >> Shift(maskB)) * 255 / Math.Max(1u, maskB >> Shift(maskB)));
                        if (maskA != 0)
                        {
                            a = (byte)(((v & maskA) >> Shift(maskA)) * 255 / Math.Max(1u, maskA >> Shift(maskA)));
                            if (a != 0) anyAlpha = true;
                        }
                    }
                    img.Set(x, y, r, g, b, a);
                }
            }

            // Many 32-bpp BMPs carry an all-zero alpha channel that means "opaque", not "invisible".
            if (bpp == 32 && !anyAlpha)
                for (int i = 3; i < img.Pixels.Length; i += 4) img.Pixels[i] = 255;

            return img;
        }

        static int Shift(uint mask)
        {
            int s = 0;
            while (s < 32 && (mask & 1) == 0) { mask >>= 1; s++; }
            return s;
        }

        static int I16(byte[] d, int o) => o + 1 < d.Length ? d[o] | (d[o + 1] << 8) : 0;
        static int I32(byte[] d, int o) => o + 3 < d.Length ? d[o] | (d[o + 1] << 8) | (d[o + 2] << 16) | (d[o + 3] << 24) : 0;
        static uint U32(byte[] d, int o) => o + 3 < d.Length ? (uint)(d[o] | (d[o + 1] << 8) | (d[o + 2] << 16) | (d[o + 3] << 24)) : 0;
    }
}