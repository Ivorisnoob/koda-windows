using Koda.Core.Cloud;

namespace Koda.Core.Tests;

public sealed class CloudQrTests
{
    [Fact]
    public void PairingLinkSurvivesQrRoundTrip()
    {
        const string link = "koda-cloud://pair?v=1&s=https%3A%2F%2Fcloud.example&m=0123456789abcdef0123456789";
        var (pixels, width, height) = CloudQrCodec.Encode(link);
        Assert.Equal(link, CloudQrCodec.Decode(pixels, width, height));
        Assert.Throws<ArgumentException>(() => CloudQrCodec.Encode("https://unrelated.example"));
    }
}
