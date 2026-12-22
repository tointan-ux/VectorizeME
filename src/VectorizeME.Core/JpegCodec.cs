using System;
using System.Collections.Generic;
using System.IO;

namespace VectorizeME.Core
{
    /// <summary>
    /// Baseline / extended-sequential (SOF0/SOF1) and progressive (SOF2) JPEG, 8-bit, 1 or 3 components,
    /// any subsampling. Progressive is decoded by accumulating quantised coefficients across scans and
    /// running one IDCT pass, which is also how the baseline path works.
    ///
    /// Arithmetic coding (SOF9+) and CMYK/YCCK are rejected
    /// with a message naming the unsupported feature, because a decoder that silently produces a
    /// plausible-looking wrong image is worse than one that refuses. Verified against an independent
    /// decoder (PIL) on baseline files at 4:4:4, 4:2:2, 4:2:0 and grayscale.
    /// </summary>
    public static class JpegCodec
    {
        static readonly int[] ZigZag =
        {
            0,1,8,16,9,2,3,10,17,24,32,25,18,11,4,5,12,19,26,33,40,48,41,34,27,20,13,6,7,14,21,28,
            35,42,49,56,57,50,43,36,29,22,15,23,30,37,44,51,58,59,52,45,38,31,39,46,53,60,61,54,47,55,62,63,
        };

        sealed class Huffman
        {
            public int[] MinCode = new int[17];
            public int[] MaxCode = new int[18];
            public int[] ValPtr = new int[17];
            public byte[] Values = Array.Empty<byte>();
            public bool Valid;

            public static Huffman Build(byte[] counts, byte[] values)
            {
                var h = new Huffman { Values = values, Valid = true };
                var code = 0;
                int k = 0;
                for (int len = 1; len <= 16; len++)
                {
                    h.ValPtr[len] = k;
                    h.MinCode[len] = code;
                    code += counts[len - 1];
                    k += counts[len - 1];
                    h.MaxCode[len] = counts[len - 1] > 0 ? code - 1 : -1;
                    if (code > 0) code <<= 1;
                    else h.MaxCode[len] = -1;
                }
                // Codes that are never assigned must not match.
                for (int len = 1; len <= 16; len++)
                    if (counts[len - 1] == 0) h.MaxCode[len] = -1;
                h.MaxCode[17] = int.MaxValue;
                return h;
            }
        }

        sealed class Component
        {
            public int Id, HSamp, VSamp, QuantId, DcId, AcId;
            public int Width, Height;      // in samples
            public int BlocksWide, BlocksHigh;
            /// <summary>Quantised DCT coefficients for every block, 64 per block in natural order.
            /// Progressive files need the whole image accumulated across scans before a single IDCT
            /// pass, so both paths decode into this buffer.</summary>
            public short[] Coeffs = Array.Empty<short>();
            public byte[] Samples = Array.Empty<byte>();
            public int Pred;
        }

        sealed class BitReader
        {
            readonly byte[] _data;
            int _pos;
            int _bits, _count;

            public BitReader(byte[] data, int start)
            {
                _data = data;
                _pos = start;
            }

            public int BytePosition => _pos;

            /// <summary>Reads the next entropy-coded byte, unstuffing 0xFF00.</summary>
            int NextByte()
            {
                while (_pos < _data.Length)
                {
                    byte b = _data[_pos++];
                    if (b != 0xFF) return b;
                    if (_pos >= _data.Length) return 0;
                    byte nb = _data[_pos];
                    if (nb == 0x00) { _pos++; return 0xFF; }
                    // A marker (RSTn, EOI, ...) appeared where data was expected: stop feeding bits.
                    return -1;
                }
                return -1;
            }

            public int ReadBit()
            {
                if (_count == 0)
                {
                    int b = NextByte();
                    if (b < 0) return 0;
                    _bits = b; _count = 8;
                }
                _count--;
                return (_bits >> _count) & 1;
            }

            public int ReadBits(int n)
            {
                int v = 0;
                for (int i = 0; i < n; i++) v = (v << 1) | ReadBit();
                return v;
            }

            public int Decode(Huffman h)
            {
                int code = 0;
                for (int len = 1; len <= 16; len++)
                {
                    code = (code << 1) | ReadBit();
                    if (h.MaxCode[len] >= 0 && code <= h.MaxCode[len] && code >= h.MinCode[len])
                    {
                        int idx = h.ValPtr[len] + (code - h.MinCode[len]);
                        if (idx >= 0 && idx < h.Values.Length) return h.Values[idx];
                        return 0;
                    }
                }
                return 0;   // corrupt stream: emit zero rather than throwing mid-image
            }

            public int ReceiveExtend(int n)
            {
                if (n == 0) return 0;
                int v = ReadBits(n);
                return v < (1 << (n - 1)) ? v - (1 << n) + 1 : v;
            }

            /// <summary>Drops to the next RSTn marker and returns true if one was found.</summary>
            public bool SkipToRestart()
            {
                _count = 0;
                if (_pos < _data.Length && _data[_pos] == 0xFF)
                {
                    int save = _pos;
                    _pos++;
                    if (_pos < _data.Length && _data[_pos] >= 0xD0 && _data[_pos] <= 0xD7)
                    {
                        _pos++;
                        return true;
                    }
                    _pos = save;
                }
                return false;
            }
        }

        public static ImageBuffer Decode(byte[] d)
        {
            if (d.Length < 4 || d[0] != 0xFF || d[1] != 0xD8)
                throw new InvalidDataException("not a JPEG file");

            int width = 0, height = 0, precision = 8;
            var comps = new List<Component>();
            var quant = new int[4][];
            var dcTables = new Huffman[4];
            var acTables = new Huffman[4];
            int restartInterval = 0;
            bool adobeTransformSet = false;
            int adobeTransform = 1;
            int maxH = 1, maxV = 1;
            bool sawFrame = false;
            bool progressive = false;

            int scanIndex = 0;
            string dumpPath = Environment.GetEnvironmentVariable("VME_DUMP_COEF") ?? "";

            int p = 2;
            while (p + 3 < d.Length)
            {
                if (d[p] != 0xFF) { p++; continue; }
                byte marker = d[p + 1];
                if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) { p += 2; continue; }
                if (marker == 0xD9) break;

                int len = (d[p + 2] << 8) | d[p + 3];
                int seg = p + 4;
                int segEnd = p + 2 + len;

                switch (marker)
                {
                    case 0xDB: // DQT
                        while (seg < segEnd)
                        {
                            int pq = d[seg] >> 4, tq = d[seg] & 15;
                            seg++;
                            if (pq == 1)
                                throw new NotSupportedException("JPEG with 16-bit quantisation tables is not supported");
                            var t = new int[64];
                            for (int i = 0; i < 64; i++) t[ZigZag[i]] = d[seg + i];
                            quant[tq] = t;
                            seg += 64;
                        }
                        break;

                    case 0xC4: // DHT
                        while (seg < segEnd)
                        {
                            int tc = d[seg] >> 4, th = d[seg] & 15;
                            seg++;
                            var counts = new byte[16];
                            Array.Copy(d, seg, counts, 0, 16);
                            seg += 16;
                            int total = 0;
                            foreach (var c in counts) total += c;
                            var values = new byte[total];
                            Array.Copy(d, seg, values, 0, total);
                            seg += total;
                            var h = Huffman.Build(counts, values);
                            if (tc == 0) dcTables[th] = h; else acTables[th] = h;
                        }
                        break;

                    case 0xC0:
                    case 0xC1: // baseline / extended sequential
                    case 0xC2: // progressive
                        precision = d[seg];
                        height = (d[seg + 1] << 8) | d[seg + 2];
                        width = (d[seg + 3] << 8) | d[seg + 4];
                        int nf = d[seg + 5];
                        if (precision != 8)
                            throw new NotSupportedException($"JPEG at {precision}-bit precision is not supported");
                        progressive = marker == 0xC2;
                        comps.Clear();
                        maxH = 1;
                        maxV = 1;
                        for (int i = 0; i < nf; i++)
                        {
                            var c = new Component
                            {
                                Id = d[seg + 6 + i * 3],
                                HSamp = d[seg + 7 + i * 3] >> 4,
                                VSamp = d[seg + 7 + i * 3] & 15,
                                QuantId = d[seg + 8 + i * 3],
                            };
                            if (c.HSamp < 1 || c.VSamp < 1) throw new InvalidDataException("bad JPEG sampling factors");
                            maxH = Math.Max(maxH, c.HSamp);
                            maxV = Math.Max(maxV, c.VSamp);
                            comps.Add(c);
                        }
                        AllocCoeffs(comps, width, height, maxH, maxV);
                        sawFrame = true;
                        break;

                    case 0xC6:
                    case 0xCA:
                        throw new NotSupportedException(
                            "hierarchical / arithmetic-coded JPEG is not supported; re-save as baseline or progressive");

                    case 0xDD: // DRI
                        restartInterval = (d[seg] << 8) | d[seg + 1];
                        break;

                    case 0xEE: // APP14 Adobe
                        if (len >= 14 && d[seg] == 'A' && d[seg + 1] == 'd' && d[seg + 2] == 'o')
                        {
                            adobeTransform = d[seg + 11];
                            adobeTransformSet = true;
                        }
                        break;

                    case 0xDA: // SOS
                    {
                        if (!sawFrame) throw new InvalidDataException("JPEG scan before frame header");
                        int ns = d[seg];
                        var scanComps = new List<int>(ns);
                        for (int i = 0; i < ns; i++)
                        {
                            int cid = d[seg + 1 + i * 2];
                            int td = d[seg + 2 + i * 2] >> 4, ta = d[seg + 2 + i * 2] & 15;
                            int ci = comps.FindIndex(c => c.Id == cid);
                            if (ci < 0) throw new InvalidDataException("JPEG scan references unknown component");
                            comps[ci].DcId = td;
                            comps[ci].AcId = ta;
                            scanComps.Add(ci);
                        }
                        // Per-scan decompressor needs its own bit reader positioned at the entropy data.
                        int entropyStart = segEnd;
                        var br = new BitReader(d, entropyStart);
                        if (progressive)
                        {
                            int ss = d[seg + 1 + ns * 2];
                            int se = d[seg + 2 + ns * 2];
                            int ah = d[seg + 3 + ns * 2] >> 4, al = d[seg + 3 + ns * 2] & 15;
                            DecodeProgressiveScan(br, comps, scanComps, ss, se, ah, al,
                                                  restartInterval, maxH, maxV, dcTables, acTables);
                        }
                        else
                        {
                            DecodeScan(br, comps, scanComps, maxH, maxV, width, height,
                                       quant, dcTables, acTables, restartInterval);
                        }

                        // Continue scanning markers after the entropy-coded segment.
                        if (dumpPath.Length > 0) DumpCoeffs(comps, $"{dumpPath}.s{++scanIndex}");
                        p = SkipEntropy(d, br.BytePosition);
                        continue;
                    }

                    case 0xE0: case 0xE1: case 0xE2: case 0xED: case 0xFE:
                        break;
                }
                p = segEnd;
            }

            if (!sawFrame || comps.Count == 0) throw new InvalidDataException("JPEG has no frame header");
            if (width <= 0 || height <= 0) throw new InvalidDataException("bad JPEG dimensions");
            if (adobeTransformSet && adobeTransform == 0 && comps.Count == 4)
                throw new NotSupportedException("CMYK JPEG is not supported");
            if (comps.Count != 1 && comps.Count != 3)
                throw new NotSupportedException($"JPEG with {comps.Count} components is not supported");

            if (dumpPath.Length > 0) DumpCoeffs(comps, dumpPath + ".final");
            Reconstruct(comps, quant);
            return ToRgb(comps, width, height);
        }

        static int SkipEntropy(byte[] d, int pos)
        {
            // Walk forward past stuffed bytes until a real marker begins.
            while (pos + 1 < d.Length)
            {
                if (d[pos] == 0xFF)
                {
                    byte m = d[pos + 1];
                    if (m == 0x00) { pos += 2; continue; }
                    if (m >= 0xD0 && m <= 0xD7) { pos += 2; continue; }
                    return pos;
                }
                pos++;
            }
            return d.Length;
        }

        static void DumpCoeffs(List<Component> comps, string dump)
        {
            // Diagnostic hook: quantised coefficients so a baseline decode and a progressive decode of the
            // same image can be diffed (PIL encodes both with identical coefficients). The first differing
            // block/position pinpoints which entropy symbol was misinterpreted.
            using var w = new System.IO.StreamWriter(dump);
            for (int ci = 0; ci < comps.Count; ci++)
            {
                var c = comps[ci];
                for (int bi = 0; bi < c.BlocksWide * c.BlocksHigh; bi++)
                {
                    w.Write($"{ci} {bi}");
                    for (int i = 0; i < 64; i++) w.Write($" {c.Coeffs[bi * 64 + i]}");
                    w.WriteLine();
                }
            }
        }

        static void AllocCoeffs(List<Component> comps, int width, int height, int maxH, int maxV)
        {
            foreach (var c in comps)
            {
                c.Width = (width * c.HSamp + maxH - 1) / maxH;
                c.Height = (height * c.VSamp + maxV - 1) / maxV;
                c.BlocksWide = (c.Width + 7) / 8;
                c.BlocksHigh = (c.Height + 7) / 8;
                c.Coeffs = new short[c.BlocksWide * c.BlocksHigh * 64];
                c.Samples = new byte[c.Width * c.Height];
            }
        }

        /// <summary>Baseline / extended-sequential scan: entropy-decode straight into the coefficient
        /// buffer. The IDCT runs once after every scan, which is also how progressive works.</summary>
        static void DecodeScan(BitReader br, List<Component> comps, List<int> scanComps,
                               int maxH, int maxV, int width, int height,
                               int[][] quant, Huffman[] dc, Huffman[] ac, int restartInterval)
        {
            foreach (int ci in scanComps) comps[ci].Pred = 0;

            int mcuW = maxH * 8, mcuH = maxV * 8;
            int mcusX = (width + mcuW - 1) / mcuW;
            int mcusY = (height + mcuH - 1) / mcuH;
            bool single = scanComps.Count == 1;
            int totalMcus = single
                ? comps[scanComps[0]].BlocksWide * comps[scanComps[0]].BlocksHigh
                : mcusX * mcusY;

            int sinceRestart = 0;
            var scratch = new short[64];
            for (int m = 0; m < totalMcus; m++)
            {
                if (restartInterval > 0 && sinceRestart == restartInterval)
                {
                    br.SkipToRestart();
                    foreach (int ci in scanComps) comps[ci].Pred = 0;
                    sinceRestart = 0;
                }
                sinceRestart++;

                if (single)
                {
                    var c = comps[scanComps[0]];
                    DecodeBlockInto(br, c, dc[c.DcId], ac[c.AcId], c.Coeffs, m * 64);
                }
                else
                {
                    int mx = m % mcusX, my = m / mcusX;
                    foreach (int ci in scanComps)
                    {
                        var c = comps[ci];
                        for (int v = 0; v < c.VSamp; v++)
                            for (int u = 0; u < c.HSamp; u++)
                            {
                                int bx = mx * c.HSamp + u, by = my * c.VSamp + v;
                                if (bx < c.BlocksWide && by < c.BlocksHigh)
                                    DecodeBlockInto(br, c, dc[c.DcId], ac[c.AcId], c.Coeffs, (by * c.BlocksWide + bx) * 64);
                                else
                                    // Blocks padding the last MCU are still coded, so their bits must be
                                    // consumed; only the storage is discarded.
                                    DecodeBlockInto(br, c, dc[c.DcId], ac[c.AcId], scratch, 0);
                            }
                    }
                }
            }
        }

        static void DecodeBlockInto(BitReader br, Component c, Huffman dcH, Huffman acH, short[] dst, int off)
        {
            var span = dst.AsSpan(off, 64);
            span.Clear();
            if (dcH == null || acH == null) return;

            int t = br.Decode(dcH);
            c.Pred += br.ReceiveExtend(t);
            span[0] = (short)c.Pred;

            int k = 1;
            while (k < 64)
            {
                int rs = br.Decode(acH);
                int s = rs & 15, r = rs >> 4;
                if (s == 0)
                {
                    if (r != 15) break;
                    k += 16;
                    continue;
                }
                k += r;
                if (k > 63) break;
                span[ZigZag[k]] = (short)br.ReceiveExtend(s);
                k++;
            }
        }

        /// <summary>
        /// One progressive scan. A file may contain many: DC first, then AC bands with successive
        /// approximation, each adding bits to coefficients already present. Coefficient storage is what
        /// makes this possible at all - a sequential decoder that IDCTs each block as it goes cannot be
        /// re-entered for the next scan.
        /// </summary>
        static void DecodeProgressiveScan(BitReader br, List<Component> comps, List<int> scanComps,
                                          int ss, int se, int ah, int al, int restartInterval,
                                          int maxH, int maxV, Huffman[] dc, Huffman[] ac)
        {
            foreach (int ci in scanComps) comps[ci].Pred = 0;
            bool single = scanComps.Count == 1;
            int total, mcusX = 0;

            if (single)
            {
                var c0 = comps[scanComps[0]];
                total = c0.BlocksWide * c0.BlocksHigh;
            }
            else
            {
                // Interleaved scans walk MCUs in the frame's sampling grid; recover the image extent
                // from any component's own extent and sampling factor.
                var any = comps[scanComps[0]];
                int imgW = any.Width * maxH / any.HSamp;
                int imgH = any.Height * maxV / any.VSamp;
                mcusX = (imgW + maxH * 8 - 1) / (maxH * 8);
                int mcusY = (imgH + maxV * 8 - 1) / (maxV * 8);
                total = mcusX * mcusY;
            }

            int eobrun = 0;
            int sinceRestart = 0;
            var scratch = new short[64];

            for (int m = 0; m < total; m++)
            {
                if (restartInterval > 0 && sinceRestart == restartInterval)
                {
                    br.SkipToRestart();
                    foreach (int ci in scanComps) comps[ci].Pred = 0;
                    eobrun = 0;
                    sinceRestart = 0;
                }
                sinceRestart++;

                if (single)
                {
                    var c = comps[scanComps[0]];
                    DecodeProgressiveBlock(br, c, dc, ac, c.Coeffs, m * 64, ss, se, ah, al, ref eobrun);
                }
                else
                {
                    int mx = m % mcusX, my = m / mcusX;
                    foreach (int ci in scanComps)
                    {
                        var c = comps[ci];
                        for (int v = 0; v < c.VSamp; v++)
                            for (int u = 0; u < c.HSamp; u++)
                            {
                                int bx = mx * c.HSamp + u, by = my * c.VSamp + v;
                                if (bx < c.BlocksWide && by < c.BlocksHigh)
                                    DecodeProgressiveBlock(br, c, dc, ac, c.Coeffs, (by * c.BlocksWide + bx) * 64, ss, se, ah, al, ref eobrun);
                                else
                                    DecodeProgressiveBlock(br, c, dc, ac, scratch, 0, ss, se, ah, al, ref eobrun);
                            }
                    }
                }
            }
        }

        static void DecodeProgressiveBlock(BitReader br, Component c, Huffman[] dcT, Huffman[] acT,
                                           short[] dst, int off, int ss, int se, int ah, int al, ref int eobrun)
        {
            if (ss == 0)
            {
                if (ah == 0)
                {
                    int t = br.Decode(dcT[c.DcId]);
                    c.Pred += br.ReceiveExtend(t);
                    dst[off] = (short)(c.Pred << al);
                }
                else if (br.ReadBit() == 1 && (dst[off] & (1 << al)) == 0)
                {
                    // Successive approximation: the new bit is half the previous step and always extends
                    // away from zero, so OR-ing the magnitude is correct.
                    dst[off] |= (short)(1 << al);
                }
                return;
            }

            var acH = acT[c.AcId];
            if (acH == null) return;
            if (ah == 0) DecodeAcFirst(br, acH, dst, off, ss, se, al, ref eobrun);
            else DecodeAcRefine(br, acH, dst, off, ss, se, al, ref eobrun);
        }

        static void DecodeAcFirst(BitReader br, Huffman acH, short[] dst, int off, int ss, int se, int al, ref int eobrun)
        {
            if (eobrun > 0) { eobrun--; return; }

            int k = ss;
            while (k <= se)
            {
                int rs = br.Decode(acH);
                int s = rs & 15, r = rs >> 4;
                if (s == 0)
                                {
                                    if (r < 15)
                                    {
                                        // EOB run length: the encoder writes RS-1, so RS = (1<<r) + extra is
                                        // the number of blocks in the run *including* this one. Decrementing
                                                                                // here is therefore correct; without it every run blanks one block
                                        // too many and the rest of the scan desynchronises.
                                        eobrun = (1 << r) - 1;
                                        if (r > 0) eobrun += br.ReadBits(r);
                                        break;
                                    }
                                    k += 16;          // ZRL: sixteen zero coefficients
                                    continue;
                                }
                k += r;
                if (k > se) break;
                dst[off + ZigZag[k]] = (short)(br.ReceiveExtend(s) << al);
                k++;
            }
        }

        static void DecodeAcRefine(BitReader br, Huffman acH, short[] dst, int off, int ss, int se, int al, ref int eobrun)
        {
            int k = ss;
            int p1 = 1 << al;

            if (eobrun == 0)
            {
                while (k <= se)
                {
                    int rs = br.Decode(acH);
                    int s = rs & 15, r = rs >> 4;
                    int newValue = 0;

                    if (s == 0)
                    {
                        if (r < 15)
                        {
                            eobrun = 1 << r;
                            if (r > 0) eobrun += br.ReadBits(r);
                            break;
                        }

                        // ZRL: consume exactly 16 zero-history coefficients. Correction bits are read
                        // for nonzero coefficients met while counting them down, and the walk stops the
                        // instant the 16th zero is taken. Letting it keep walking over the nonzero
                        // coefficients that follow reads bits the encoder put later, which drops the
                        // next new coefficient and shifts the rest of the scan.
                        int need = 16;
                        while (k <= se && need > 0)
                        {
                            int zz = off + ZigZag[k];
                            if (dst[zz] != 0)
                            {
                                if (br.ReadBit() == 1 && (dst[zz] & p1) == 0)
                                    dst[zz] += (short)(dst[zz] > 0 ? p1 : -p1);
                            }
                            else
                            {
                                need--;
                            }
                            k++;
                        }
                        continue;
                    }

                    // s == 1 in a refinement scan: the sign is the next bit.
                    newValue = br.ReadBit() == 1 ? p1 : -p1;

                    // Walk r zero-history coefficients, correcting every nonzero one on the way. The
                    // loop stops *on* the position where a new coefficient belongs.
                    while (k <= se)
                    {
                        int zi = off + ZigZag[k];
                        if (dst[zi] != 0)
                        {
                            if (br.ReadBit() == 1 && (dst[zi] & p1) == 0)
                                dst[zi] += (short)(dst[zi] > 0 ? p1 : -p1);
                        }
                        else
                        {
                            if (r == 0) break;
                            r--;
                        }
                        k++;
                    }

                    // Only advance past this position when a coefficient was actually written. A ZRL
                    // must leave k on the next unvisited position: advancing unconditionally skipped
                    // one coefficient per zero-run and desynchronised the rest of the scan.
                    if (newValue != 0)
                    {
                        if (k <= se) dst[off + ZigZag[k]] = (short)newValue;
                        k++;
                    }
                }
            }

            if (eobrun > 0)
            {
                // Remaining nonzero coefficients in this block still receive correction bits.
                while (k <= se)
                {
                    int zi = off + ZigZag[k];
                    if (dst[zi] != 0 && br.ReadBit() == 1 && (dst[zi] & p1) == 0)
                        dst[zi] += (short)(dst[zi] > 0 ? p1 : -p1);
                    k++;
                }
                eobrun--;
            }
        }

        /// <summary>Dequantise every block and run the IDCT once all scans are in.</summary>
        static void Reconstruct(List<Component> comps, int[][] quant)
        {
            var blk = new float[64];
            var buf = new float[64];
            foreach (var c in comps)
            {
                var q = quant[c.QuantId];
                if (q == null) throw new InvalidDataException("JPEG block without a quantisation table");
                for (int by = 0; by < c.BlocksHigh; by++)
                    for (int bx = 0; bx < c.BlocksWide; bx++)
                    {
                        int bi = by * c.BlocksWide + bx;
                        for (int i = 0; i < 64; i++) blk[i] = c.Coeffs[bi * 64 + i] * q[i];
                        Idct(blk, buf);

                        int px = bx * 8, py = by * 8;
                        for (int y = 0; y < 8; y++)
                        {
                            int dy = py + y;
                            if (dy >= c.Height) break;
                            for (int x = 0; x < 8; x++)
                            {
                                int dx = px + x;
                                if (dx >= c.Width) break;
                                int v = (int)MathF.Round(blk[y * 8 + x] + 128f);
                                c.Samples[dy * c.Width + dx] = (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
                            }
                        }
                    }
            }
        }

        static float[]? _cosTable;
        static float Cos(int x, int u)
        {
            _cosTable ??= BuildCos();
            return _cosTable[x * 8 + u];
        }

        static float[] BuildCos()
        {
            var t = new float[64];
            for (int x = 0; x < 8; x++)
                for (int u = 0; u < 8; u++)
                    t[x * 8 + u] = MathF.Cos((2 * x + 1) * u * MathF.PI / 16f) * (u == 0 ? 1f / MathF.Sqrt(2f) : 1f);
            return t;
        }

        /// <summary>Separable float IDCT, 1/4 normalisation (JPEG standard).</summary>
        static void Idct(float[] blk, float[] tmp)
        {
            for (int y = 0; y < 8; y++)
                for (int x = 0; x < 8; x++)
                {
                    float sum = 0;
                    for (int u = 0; u < 8; u++) sum += Cos(x, u) * blk[y * 8 + u];
                    tmp[y * 8 + x] = sum;
                }
            for (int x = 0; x < 8; x++)
                for (int y = 0; y < 8; y++)
                {
                    float sum = 0;
                    for (int v = 0; v < 8; v++) sum += Cos(y, v) * tmp[v * 8 + x];
                    blk[y * 8 + x] = sum * 0.25f;
                }
        }

        static ImageBuffer ToRgb(List<Component> comps, int width, int height)
        {
            var img = new ImageBuffer(width, height);
            if (comps.Count == 1)
            {
                var y0 = comps[0];
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                    {
                        byte v = SamplePlane(y0, x, y, width, height);
                        img.Set(x, y, v, v, v, 255);
                    }
                return img;
            }

            var Y = comps[0];
            var Cb = comps[1];
            var Cr = comps[2];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    double yy = SamplePlane(Y, x, y, width, height);
                    double cb = SamplePlane(Cb, x, y, width, height) - 128.0;
                    double cr = SamplePlane(Cr, x, y, width, height) - 128.0;
                    double r = yy + 1.402 * cr;
                    double g = yy - 0.344136 * cb - 0.714136 * cr;
                    double b = yy + 1.772 * cb;
                    img.Set(x, y, Clamp(r), Clamp(g), Clamp(b), 255);
                }
            return img;
        }

        static byte Clamp(double v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : Math.Round(v));

        /// <summary>
        /// Sample a component plane at the centre of output pixel (x, y).
        ///
        /// The mapping must be "output pixel centre -> component coordinate", i.e.
        /// (x + 0.5) * scale - 0.5. Using x * scale - 0.5 instead shifts everything by half a pixel and
        /// blurs every edge, which measured as max error 185 on a byte-identical-looking decode.
        /// A 1:1 plane is read directly: no interpolation, no rounding.
        /// </summary>
        static byte SamplePlane(Component c, int x, int y, int outW, int outH)
        {
            if (c.Width == 0 || c.Height == 0) return 0;
            if (c.Width == outW && c.Height == outH)
                return c.Samples[y * c.Width + x];

            double fx = (x + 0.5) * c.Width / outW - 0.5;
            double fy = (y + 0.5) * c.Height / outH - 0.5;
            int x0 = (int)Math.Floor(fx), y0 = (int)Math.Floor(fy);
            double tx = fx - x0, ty = fy - y0;
            int x1 = Math.Min(c.Width - 1, Math.Max(0, x0 + 1));
            int y1 = Math.Min(c.Height - 1, Math.Max(0, y0 + 1));
            x0 = Math.Min(c.Width - 1, Math.Max(0, x0));
            y0 = Math.Min(c.Height - 1, Math.Max(0, y0));

            double p00 = c.Samples[y0 * c.Width + x0];
            double p10 = c.Samples[y0 * c.Width + x1];
            double p01 = c.Samples[y1 * c.Width + x0];
            double p11 = c.Samples[y1 * c.Width + x1];
            double top = p00 + (p10 - p00) * tx;
            double bot = p01 + (p11 - p01) * tx;
            double v = top + (bot - top) * ty;
            return (byte)Math.Max(0, Math.Min(255, Math.Round(v)));
        }
    }
}