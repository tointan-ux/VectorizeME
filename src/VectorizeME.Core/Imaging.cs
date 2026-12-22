using System;
using System.IO;
using System.IO.Compression;

namespace VectorizeME.Core
{
    /// <summary>Simple 8-bit RGBA raster, row-major, 4 bytes per pixel.</summary>
    public sealed class ImageBuffer
    {
        public int Width { get; }
        public int Height { get; }
        public byte[] Pixels { get; }   // RGBA

        public ImageBuffer(int width, int height)
        {
            if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            Width = width; Height = height;
            Pixels = new byte[width * height * 4];
        }

        public ImageBuffer(int width, int height, byte[] rgba)
        {
            if (rgba.Length != width * height * 4) throw new ArgumentException("buffer size mismatch");
            Width = width; Height = height; Pixels = rgba;
        }

        public int Index(int x, int y) => (y * Width + x) * 4;

        public (byte r, byte g, byte b, byte a) Get(int x, int y)
        {
            int i = Index(x, y);
            return (Pixels[i], Pixels[i + 1], Pixels[i + 2], Pixels[i + 3]);
        }

        public void Set(int x, int y, byte r, byte g, byte b, byte a)
        {
            int i = Index(x, y);
            Pixels[i] = r; Pixels[i + 1] = g; Pixels[i + 2] = b; Pixels[i + 3] = a;
        }

        public ImageBuffer Clone()
        {
            var c = new ImageBuffer(Width, Height);
            Buffer.BlockCopy(Pixels, 0, c.Pixels, 0, Pixels.Length);
            return c;
        }

        /// <summary>Flatten onto an opaque backdrop (matches "flatten to white" import behaviour).</summary>
        public ImageBuffer FlattenOn(byte br, byte bg, byte bb)
        {
            var o = new ImageBuffer(Width, Height);
            for (int y = 0; y < Height; y++)
                for (int x = 0; x < Width; x++)
                {
                    var (r, g, b, a) = Get(x, y);
                    double al = a / 255.0;
                    o.Set(x, y,
                        (byte)Math.Round(r * al + br * (1 - al)),
                        (byte)Math.Round(g * al + bg * (1 - al)),
                        (byte)Math.Round(b * al + bb * (1 - al)), 255);
                }
            return o;
        }

        public bool HasTransparency()
        {
            for (int i = 3; i < Pixels.Length; i += 4) if (Pixels[i] < 250) return true;
            return false;
        }

        /// <summary>Nearest-neighbour downscale to keep working size bounded (large photos).</summary>
        public ImageBuffer DownscaleTo(int maxDim)
        {
            int m = Math.Max(Width, Height);
            if (m <= maxDim) return this;
            double s = (double)maxDim / m;
            int nw = Math.Max(1, (int)Math.Round(Width * s));
            int nh = Math.Max(1, (int)Math.Round(Height * s));
            var o = new ImageBuffer(nw, nh);
            for (int y = 0; y < nh; y++)
            {
                int sy = Math.Min(Height - 1, (int)(y / s));
                for (int x = 0; x < nw; x++)
                {
                    int sx = Math.Min(Width - 1, (int)(x / s));
                    int si = Index(sx, sy), di = o.Index(x, y);
                    o.Pixels[di] = Pixels[si];
                    o.Pixels[di + 1] = Pixels[si + 1];
                    o.Pixels[di + 2] = Pixels[si + 2];
                    o.Pixels[di + 3] = Pixels[si + 3];
                }
            }
            return o;
        }
    }

    /// <summary>
    /// Minimal, self-contained PNG reader/writer (8-bit, colour types 0/2/3/4/6, non-interlaced).
    /// Written from the PNG specification; no external imaging dependency.
    /// </summary>
    public static class PngCodec
    {
        static readonly uint[] CrcTable = BuildCrcTable();

        static uint[] BuildCrcTable()
        {
            var t = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                t[n] = c;
            }
            return t;
        }

        static uint Crc(byte[] d, int off, int len)
        {
            uint c = 0xFFFFFFFFu;
            for (int i = 0; i < len; i++) c = CrcTable[(c ^ d[off + i]) & 0xFF] ^ (c >> 8);
            return c ^ 0xFFFFFFFFu;
        }

        static int ReadInt(byte[] d, int o) => (d[o] << 24) | (d[o + 1] << 16) | (d[o + 2] << 8) | d[o + 3];

        public static ImageBuffer Load(string path) => Decode(File.ReadAllBytes(path));

        public static ImageBuffer Decode(byte[] data)
        {
            if (data.Length < 8 || data[0] != 0x89 || data[1] != 0x50 || data[2] != 0x4E || data[3] != 0x47)
                throw new InvalidDataException("not a PNG file");

            int p = 8, width = 0, height = 0, bitDepth = 8, colorType = 0, interlace = 0;
            byte[] palette = Array.Empty<byte>();
            byte[] trns = Array.Empty<byte>();
            using var idat = new MemoryStream();

            while (p + 8 <= data.Length)
            {
                int len = ReadInt(data, p);
                string type = System.Text.Encoding.ASCII.GetString(data, p + 4, 4);
                int dOff = p + 8;
                if (type == "IHDR")
                {
                    width = ReadInt(data, dOff);
                    height = ReadInt(data, dOff + 4);
                    bitDepth = data[dOff + 8];
                    colorType = data[dOff + 9];
                    interlace = data[dOff + 12];
                }
                else if (type == "PLTE") { palette = new byte[len]; Array.Copy(data, dOff, palette, 0, len); }
                else if (type == "tRNS") { trns = new byte[len]; Array.Copy(data, dOff, trns, 0, len); }
                else if (type == "IDAT") idat.Write(data, dOff, len);
                else if (type == "IEND") break;
                p = dOff + len + 4;
            }

            if (bitDepth != 8) throw new NotSupportedException($"PNG bit depth {bitDepth} not supported (8 only)");
            if (interlace != 0) throw new NotSupportedException("interlaced PNG not supported");

            idat.Position = 0;
            byte[] raw;
            using (var z = new ZLibStream(idat, CompressionMode.Decompress))
            using (var ms = new MemoryStream())
            {
                z.CopyTo(ms);
                raw = ms.ToArray();
            }

            int channels = colorType switch
            {
                0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4,
                _ => throw new NotSupportedException($"PNG colour type {colorType} not supported")
            };
            int stride = width * channels;
            var img = new ImageBuffer(width, height);
            var prev = new byte[stride];
            var cur = new byte[stride];
            int rp = 0;

            for (int y = 0; y < height; y++)
            {
                int filter = raw[rp++];
                Array.Copy(raw, rp, cur, 0, stride);
                rp += stride;
                Unfilter(filter, cur, prev, channels);

                for (int x = 0; x < width; x++)
                {
                    byte r, g, b, a = 255;
                    int ci = x * channels;
                    switch (colorType)
                    {
                        case 0: r = g = b = cur[ci]; break;
                        case 2: r = cur[ci]; g = cur[ci + 1]; b = cur[ci + 2]; break;
                        case 3:
                            {
                                int idx = cur[ci];
                                r = palette[idx * 3]; g = palette[idx * 3 + 1]; b = palette[idx * 3 + 2];
                                if (trns.Length > idx) a = trns[idx];
                                break;
                            }
                        case 4: r = g = b = cur[ci]; a = cur[ci + 1]; break;
                        default: r = cur[ci]; g = cur[ci + 1]; b = cur[ci + 2]; a = cur[ci + 3]; break;
                    }
                    img.Set(x, y, r, g, b, a);
                }
                (prev, cur) = (cur, prev);
            }
            return img;
        }

        static void Unfilter(int filter, byte[] cur, byte[] prev, int bpp)
        {
            int n = cur.Length;
            switch (filter)
            {
                case 0: break;
                case 1:
                    for (int i = bpp; i < n; i++) cur[i] = (byte)(cur[i] + cur[i - bpp]);
                    break;
                case 2:
                    for (int i = 0; i < n; i++) cur[i] = (byte)(cur[i] + prev[i]);
                    break;
                case 3:
                    for (int i = 0; i < n; i++)
                    {
                        int left = i >= bpp ? cur[i - bpp] : 0;
                        cur[i] = (byte)(cur[i] + ((left + prev[i]) >> 1));
                    }
                    break;
                case 4:
                    for (int i = 0; i < n; i++)
                    {
                        int a = i >= bpp ? cur[i - bpp] : 0;
                        int b = prev[i];
                        int c = i >= bpp ? prev[i - bpp] : 0;
                        int pp = a + b - c;
                        int pa = Math.Abs(pp - a), pb = Math.Abs(pp - b), pc = Math.Abs(pp - c);
                        int pred = (pa <= pb && pa <= pc) ? a : (pb <= pc ? b : c);
                        cur[i] = (byte)(cur[i] + pred);
                    }
                    break;
                default: throw new InvalidDataException($"bad PNG filter {filter}");
            }
        }

        public static void Save(string path, ImageBuffer img)
        {
            using var fs = File.Create(path);
            fs.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

            var ihdr = new byte[13];
            WriteInt(ihdr, 0, img.Width);
            WriteInt(ihdr, 4, img.Height);
            ihdr[8] = 8; ihdr[9] = 6; ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
            WriteChunk(fs, "IHDR", ihdr);

            using var ms = new MemoryStream();
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                var row = new byte[img.Width * 4 + 1];
                for (int y = 0; y < img.Height; y++)
                {
                    row[0] = 0;
                    Buffer.BlockCopy(img.Pixels, y * img.Width * 4, row, 1, img.Width * 4);
                    z.Write(row, 0, row.Length);
                }
            }
            WriteChunk(fs, "IDAT", ms.ToArray());
            WriteChunk(fs, "IEND", Array.Empty<byte>());
        }

        static void WriteInt(byte[] b, int o, int v)
        {
            b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
        }

        static void WriteChunk(Stream s, string type, byte[] payload)
        {
            var len = new byte[4]; WriteInt(len, 0, payload.Length); s.Write(len);
            var t = System.Text.Encoding.ASCII.GetBytes(type);
            s.Write(t);
            s.Write(payload);
            var crcBuf = new byte[4 + payload.Length];
            Buffer.BlockCopy(t, 0, crcBuf, 0, 4);
            Buffer.BlockCopy(payload, 0, crcBuf, 4, payload.Length);
            var crc = new byte[4]; WriteInt(crc, 0, (int)Crc(crcBuf, 0, crcBuf.Length));
            s.Write(crc);
        }
    }
}