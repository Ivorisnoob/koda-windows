using Koda.Core.Cloud;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Koda.Friends;

/// <summary>A picture for the card: cropped to its middle square and small enough to travel with
/// it, less sharp before it gets smaller.</summary>
internal static class FriendPicture
{
    /// <summary>The JPEG in base64, or null when the file isn't a picture Windows can read.</summary>
    public static async Task<string?> ReadAsync(StorageFile file)
    {
        try
        {
            using var stream = await file.OpenAsync(FileAccessMode.Read);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            foreach (uint side in new uint[] { FriendsText.PictureSide, 208, 160, 112 })
            {
                // The oriented sizes: a phone's photo is stored on its side.
                var scale = side / (double)Math.Min(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight);
                var (across, down) = (Math.Max(side, (uint)Math.Round(decoder.OrientedPixelWidth * scale)), Math.Max(side, (uint)Math.Round(decoder.OrientedPixelHeight * scale)));
                var turned = decoder.OrientedPixelWidth != decoder.PixelWidth;
                var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, new BitmapTransform
                {
                    // Scaling comes before turning, cropping after it.
                    ScaledWidth = turned ? down : across, ScaledHeight = turned ? across : down, InterpolationMode = BitmapInterpolationMode.Fant,
                    Bounds = new BitmapBounds { X = (across - side) / 2, Y = (down - side) / 2, Width = side, Height = side },
                }, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
                var data = pixels.DetachPixelData();
                foreach (var quality in new[] { 0.85, 0.7, 0.55 })
                {
                    using var into = new InMemoryRandomAccessStream();
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, into,
                        new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(quality, Windows.Foundation.PropertyType.Single) });
                    encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, side, side, 96, 96, data);
                    await encoder.FlushAsync();
                    if (into.Size > (ulong)FriendsText.PictureBytes) continue;
                    var bytes = new byte[into.Size];
                    using var reader = new DataReader(into.GetInputStreamAt(0));
                    await reader.LoadAsync((uint)into.Size);
                    reader.ReadBytes(bytes);
                    return Convert.ToBase64String(bytes);
                }
            }

            return null;
        }
        catch (Exception) { return null; }
    }
}
