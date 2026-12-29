using ZXing;
using ZXing.Common;
using ZXing.QrCode;

namespace Koda.Core.Cloud;

internal static class CloudQrCodec
{
    /// <summary>Koda Cloud's own codes: a pairing, an invite to be friends, a safety code. Each
    /// square is a whole number of pixels with the quiet edge around them, however much it holds.</summary>
    internal static (byte[] pixels, int width, int height) Encode(string link)
    {
        if (link.Length > 1024 || !link.StartsWith("koda-cloud://", StringComparison.Ordinal))
            throw new ArgumentException("Expected a Koda Cloud code.");
        // At no size of its own it is one pixel to a square, edge included.
        var own = new QRCodeWriter().encode(link, BarcodeFormat.QR_CODE, 0, 0);
        const int scale = 6;
        var bits = new QRCodeWriter().encode(link, BarcodeFormat.QR_CODE, own.Width * scale, own.Height * scale);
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

    /// <summary>The pairing link in a picture; any other code is none.</summary>
    internal static string? Decode(byte[] pixels, int width, int height) => Read(pixels, width, height) is { } text && PairLink(text) ? text : null;

    internal static string? Read(byte[] pixels, int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height * 4 != pixels.Length) return null;
        var reader = new BarcodeReaderGeneric
        {
            AutoRotate = true,
            Options = new DecodingOptions { TryHarder = true, PossibleFormats = [BarcodeFormat.QR_CODE] },
        };
        return reader.Decode(pixels, width, height, RGBLuminanceSource.BitmapFormat.BGRA32)?.Text;
    }

    private static bool PairLink(string text) => text.Length is <= 1024 and > 17
        && text.StartsWith("koda-cloud://pair?", StringComparison.Ordinal);
}
