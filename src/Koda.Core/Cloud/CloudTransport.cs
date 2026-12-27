using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Koda.Core.Cloud;

internal interface ICloudTransport
{
    Task<byte[]> SendAsync(Uri origin, HttpMethod method, string path, byte[]? body, string? token, CancellationToken ct);

    /// <summary>The same request with whatever the server answered, a refusal included: friends' client reads those itself.</summary>
    Task<(int Status, byte[] Body)> ExchangeAsync(Uri origin, HttpMethod method, string path, byte[]? body, string? token, CancellationToken ct)
        => throw new NotSupportedException();
}

internal sealed class CloudTransport : ICloudTransport
{
    // Never forward signed requests or credentials to a different origin via redirects.
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    }) { Timeout = TimeSpan.FromSeconds(45), MaxResponseContentBufferSize = 32 * 1024 * 1024 };

    public async Task<byte[]> SendAsync(Uri origin, HttpMethod method, string path, byte[]? body, string? token, CancellationToken ct)
    {
        var (status, bytes) = await ExchangeAsync(origin, method, path, body, token, ct);
        if (status is >= 200 and < 300) return bytes;
        string? code = null;
        try { code = JsonNode.Parse(bytes)?["code"]?.GetValue<string>(); }
        catch (System.Text.Json.JsonException) { }
        catch (InvalidOperationException) { }
        code ??= $"http_{status}";
        throw new CloudException(code, $"The Koda Cloud server refused the request ({code}).");
    }

    public async Task<(int Status, byte[] Body)> ExchangeAsync(Uri origin, HttpMethod method, string path, byte[]? body, string? token, CancellationToken ct)
    {
        if (!path.StartsWith('/') || path.StartsWith("//") || path.Contains('\\'))
            throw new ArgumentException("Expected a Cloud API path.", nameof(path));
        var url = new Uri(origin, path);
        if (url.GetLeftPart(UriPartial.Authority) != origin.GetLeftPart(UriPartial.Authority))
            throw new ArgumentException("The Cloud request left its server.", nameof(path));
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.ParseAdd("application/x-protobuf");
        if (token is not null) request.Headers.Authorization = new("Bearer", token);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        }
        using var response = await Client.SendAsync(request, ct);
        return ((int)response.StatusCode, await response.Content.ReadAsByteArrayAsync(ct));
    }
}
