using Koda.Core.Cloud;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

namespace Koda.Pages;

internal static class CloudQr
{
    internal static async Task SetCodeAsync(Image target, string link)
    {
        var (pixels, width, height) = CloudQrCodec.Encode(link);
        using var bitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Premultiplied);
        using var writer = new DataWriter();
        writer.WriteBytes(pixels);
        bitmap.CopyFromBuffer(writer.DetachBuffer());
        var source = new SoftwareBitmapSource();
        await source.SetBitmapAsync(bitmap);
        target.Source = source;
    }

    // The camera opens only on the user's button press, reads frames locally and never records
    // or sends images. The pairing service still validates the scanned link and compares digits.
    internal static async Task<string?> ScanAsync(Image preview, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        using var capture = new MediaCapture();
        await capture.InitializeAsync(new MediaCaptureInitializationSettings
        {
            StreamingCaptureMode = StreamingCaptureMode.Video,
            MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            SharingMode = MediaCaptureSharingMode.SharedReadOnly,
        });
        var color = capture.FrameSources.Values.FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color
            && s.Info.MediaStreamType == MediaStreamType.VideoPreview)
            ?? capture.FrameSources.Values.FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color);
        if (color is null) return null;
        using var reader = await capture.CreateFrameReaderAsync(color, MediaEncodingSubtypes.Argb32);
        reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
        if (await reader.StartAsync() != MediaFrameReaderStartStatus.Success) return null;
        var source = new SoftwareBitmapSource();
        preview.Source = source;
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var frame = reader.TryAcquireLatestFrame();
                using var shot = frame?.VideoMediaFrame?.SoftwareBitmap;
                if (shot is not null && shot.PixelWidth is > 0 and <= 4096 && shot.PixelHeight is > 0 and <= 4096)
                {
                    using var bitmap = SoftwareBitmap.Convert(shot, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                    var bytes = new byte[checked(bitmap.PixelWidth * bitmap.PixelHeight * 4)];
                    var buffer = new Windows.Storage.Streams.Buffer((uint)bytes.Length) { Length = (uint)bytes.Length };
                    bitmap.CopyToBuffer(buffer);
                    using var data = DataReader.FromBuffer(buffer);
                    data.ReadBytes(bytes);
                    await source.SetBitmapAsync(bitmap);
                    var result = await Task.Run(() => CloudQrCodec.Decode(bytes, bitmap.PixelWidth, bitmap.PixelHeight), token);
                    if (result is not null) return result;
                }
                await Task.Delay(150, token);
            }
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        finally { await reader.StopAsync(); preview.Source = null; }
    }
}
