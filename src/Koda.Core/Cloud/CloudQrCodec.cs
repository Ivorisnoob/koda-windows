using ZXing;
using ZXing.Common;
using ZXing.QrCode;

namespace Koda.Core.Cloud;

internal static class CloudQrCodec
{
    internal static (byte[] pixels, int width, int height) Encode(string link)
    {
        if (!PairLink(link)) throw new ArgumentException("Expected a Koda Cloud pairing link.");
        const int size = 260;
        var bits = new QRCodeWriter().encode(link, BarcodeFormat.QR_CODE, size, size);
        var pixels = new byte[bits.Width * bits.Height * 4];
        for (var y = 0; y < bits.Height; y++)
            for (var x = 0; x < bits.Width; x++)
            {
                var channel = bits[x, y] ? (byte)0 : (byte)255;
                var offset = 4 * (y * bits.Width + x);
                pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = channel;
                pixels[offset + 3] = 255;
            }

        return (pixels, bits.Width, bits.Height);
    }

    internal static string? Decode(byte[] pixels, int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height * 4 != pixels.Length) return null;
        var reader = new BarcodeReaderGeneric
        {
            AutoRotate = true,
            Options = new DecodingOptions { TryHarder = true, PossibleFormats = [BarcodeFormat.QR_CODE] },
        };
        var result = reader.Decode(pixels, width, height, RGBLuminanceSource.BitmapFormat.BGRA32)?.Text;
        return result is not null && PairLink(result) ? result : null;
    }

    private static bool PairLink(string text) => text.Length is <= 1024 and > 17
        && text.StartsWith("koda-cloud://pair?", StringComparison.Ordinal);
}
