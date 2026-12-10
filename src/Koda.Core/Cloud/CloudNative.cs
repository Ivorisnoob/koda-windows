using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Koda.Core.Cloud;

internal interface ICloudNative
{
    JsonObject Call(string method, JsonObject? args = null);
}

internal sealed class CloudNative : ICloudNative
{
    private const string Library = "koda_client";

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    private static extern IntPtr koda_call(byte[] request, nuint length, out nuint replyLength);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    private static extern void koda_free(IntPtr reply, nuint length);

    public JsonObject Call(string method, JsonObject? args = null)
    {
        var request = JsonSerializer.SerializeToUtf8Bytes(new JsonObject
        {
            ["method"] = method, ["params"] = args ?? new JsonObject(),
        });
        try
        {
            var pointer = koda_call(request, (nuint)request.Length, out var size);
            if (pointer == IntPtr.Zero) throw new CloudException("native_error", "The Cloud client gave no reply.");
            try
            {
                var reply = new byte[checked((int)size)];
                try
                {
                    Marshal.Copy(pointer, reply, 0, reply.Length);
                    if (JsonNode.Parse(reply) is JsonObject result)
                    {
                        if (result["ok"] is JsonObject ok) return ok;
                        if (result["ok"] is not null || result.ContainsKey("ok")) return new();
                        if (result["error"] is JsonObject error)
                            throw new CloudException(error["kind"]?.GetValue<string>() ?? "native_error",
                                error["message"]?.GetValue<string>() ?? "The Cloud client refused the operation.");
                    }
                    throw new CloudException("native_error", "The Cloud client gave an invalid reply.");
                }
                finally { CryptographicOperations.ZeroMemory(reply); }
            }
            finally { koda_free(pointer, size); }
        }
        catch (DllNotFoundException)
        {
            throw new CloudException("unavailable", "This build does not include the Koda Cloud client.");
        }
        finally { CryptographicOperations.ZeroMemory(request); }
    }
}

public sealed class CloudException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
