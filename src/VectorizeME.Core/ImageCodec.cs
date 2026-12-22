using System;
using System.IO;

namespace VectorizeME.Core
{
    /// <summary>
    /// Format dispatch by magic bytes. Kept separate from the decoders so the CLI never has to know
    /// which formats exist, and so a new format is one registration rather than a search for every
    /// call site. No third-party imaging libraries are used anywhere in this project.
    /// </summary>
    public static class ImageCodec
    {
        public static ImageBuffer Load(string path) => Decode(File.ReadAllBytes(path));

        public static string DescribeFormat(byte[] data)
        {
            if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
                return "PNG";
            if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
                return "JPEG";
            if (data.Length >= 2 && data[0] == (byte)'B' && data[1] == (byte)'M')
                return "BMP";
            if (data.Length >= 6 && data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F')
                return "GIF (not supported)";
            return "unknown";
        }

        public static ImageBuffer Decode(byte[] data)
        {
            if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
                return PngCodec.Decode(data);
            if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
                return JpegCodec.Decode(data);
            if (data.Length >= 2 && data[0] == (byte)'B' && data[1] == (byte)'M')
                return BmpCodec.Decode(data);

            throw new NotSupportedException(
                $"unsupported image format ({DescribeFormat(data)}); this build reads PNG, baseline JPEG and BMP");
        }
    }
}