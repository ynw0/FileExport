using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace FileExport.Server;

internal static class BindingApi
{
    internal static void Map(WebApplication app)
    {
        var routes = app.MapGroup("/stations/{stationId:guid}/bindings");
        routes.MapGet("/current", (Guid stationId, HttpContext http, BindingStore store) =>
            HandleAsync(stationId, http, store, false, null, null));
        routes.MapPost("", (Guid stationId, BindRequest request, HttpContext http, BindingStore store) =>
            HandleAsync(stationId, http, store, true, request, null)).RequireRateLimiting("credentials");
        routes.MapDelete("/{bindingId:guid}", (Guid stationId, Guid bindingId, HttpContext http, BindingStore store) =>
            HandleAsync(stationId, http, store, true, null, bindingId)).RequireRateLimiting("credentials");
    }

    private static async Task<IResult> HandleAsync(Guid stationId, HttpContext http, BindingStore store,
        bool change, BindRequest? request, Guid? releaseId)
    {
        // 证书取自 Kestrel 已验证的 TLS 连接，拒绝使用客户端自报的设备身份。
        if (!http.Request.IsHttps) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var certificate = await http.Connection.GetClientCertificateAsync(http.RequestAborted);
        if (certificate is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (request is { IsValid: false } || releaseId == Guid.Empty) return Results.BadRequest();

        AdminCredentials? admin = null;
        if (change)
        {
            admin = ReadCredentials(http.Request.Headers.Authorization.ToString());
            if (admin is null) return Results.Unauthorized();
        }
        http.Response.Headers.CacheControl = "no-store";
        return await store.ExecuteAsync(stationId, certificate.GetCertHashString(HashAlgorithmName.SHA256),
            admin, request, releaseId, http.RequestAborted);
    }

    private static AdminCredentials? ReadCredentials(string header)
    {
        if (!AuthenticationHeaderValue.TryParse(header, out var value) ||
            !value.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase) ||
            value.Parameter is not { Length: > 0 and <= 4096 } encoded) return null;
        try
        {
            var decoded = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(encoded));
            int colon = decoded.IndexOf(':');
            if (colon < 1 || colon > 120 || decoded.Length - colon - 1 is < 1 or > 256) return null;
            return new AdminCredentials(decoded[..colon], decoded[(colon + 1)..]);
        }
        catch (FormatException) { return null; }
        catch (DecoderFallbackException) { return null; }
    }
}
