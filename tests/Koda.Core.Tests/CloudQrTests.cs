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

    [Theory]
    [InlineData("koda-cloud://invite?v=1&s=https%3A%2F%2Fkoda-cloud.onrender.com&i=0123456789abcdef0123456789#AbCdEfGhIjKlMnOpQrStUvWxYz0123456789-_AbCdE.0123456789abcdef0123456789abcdef")]
    [InlineData("koda-cloud://safety?v=1&d=012345678901234567890123456789012345678901234567890123456789")]
    public void FriendsCodesAreDrawnButNeverTakenForAPairing(string link)
    {
        var (pixels, width, height) = CloudQrCodec.Encode(link);
        Assert.Equal(link, CloudQrCodec.Read(pixels, width, height));
        Assert.Null(CloudQrCodec.Decode(pixels, width, height));
        // A camera needs the white around it: nothing dark in the outer four squares.
        Assert.Equal(0, width % 6);
        for (var x = 0; x < width; x++) Assert.Equal(255, pixels[4 * (23 * width + x)]);
        Assert.Equal(0, pixels[4 * (24 * width + 24)]);
    }
}
