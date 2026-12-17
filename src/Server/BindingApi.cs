
namespace FileExport.Server;

internal static class BindingApi
{
    internal static void Map(WebApplication app)
    {
        var routes = app.MapGroup("/stations/{stationId:guid}/bindings");
        routes.MapGet("/current", (Guid stationId, string? deviceInstance, string? hardwareSerial, HttpContext http, BindingStore store) =>
            deviceInstance is not null || hardwareSerial is not null
                ? store.ReadObservedAsync(stationId, http, deviceInstance, hardwareSerial)
                : HandleAsync(stationId, http, store, null, null, null));
        app.MapGet("/stations/{stationId:guid}/export-devices", (Guid stationId, HttpContext http, BindingStore store) =>
            store.ListExportDevicesAsync(stationId, http));
        routes.MapPost("", (Guid stationId, BindRequest request, HttpContext http, BindingStore store, Sessions sessions) =>
            HandleAsync(stationId, http, store, sessions, request, null));
        routes.MapDelete("/{bindingId:guid}", (Guid stationId, Guid bindingId, HttpContext http, BindingStore store, Sessions sessions) =>
            HandleAsync(stationId, http, store, sessions, null, bindingId));
        routes.MapPost("/available", FilterAvailableAsync);
        routes.MapPost("/prepare", PrepareAsync);
        routes.MapPost("/prepare/cancel", CancelPreparationAsync);
    }

    private static async Task<IResult> HandleAsync(Guid stationId, HttpContext http, BindingStore store,
        Sessions? sessions, BindRequest? request, Guid? releaseId)
    {
        // 证书取自 Kestrel 已验证的 TLS 连接，拒绝使用客户端自报的设备身份。
        if (!http.Request.IsHttps) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var fingerprint = await StationCertificate.GetFingerprintAsync(http, http.RequestAborted);
        if (fingerprint is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (request is { IsValid: false } || releaseId == Guid.Empty) return Results.BadRequest();

        Actor? admin = null;
        if (sessions is not null)
        {
            admin = await sessions.FindAsync(http);
            if (admin is null) return Results.Unauthorized();
            if (!admin.Has("Admin")) return Results.StatusCode(403);
        }
        http.Response.Headers.CacheControl = "no-store";
        return await store.ExecuteAsync(stationId, fingerprint,
            admin?.Id, request, releaseId, http.RequestAborted);
    }

    private static async Task<IResult> PrepareAsync(Guid stationId, MediaPreparation input, HttpContext http,
        Sessions sessions, BindingStore store)
    {
        var fingerprint = await StationCertificate.GetFingerprintAsync(http, http.RequestAborted);
        if (!http.Request.IsHttps || fingerprint is null) return Results.StatusCode(403);
        var actor = await sessions.FindAsync(http);
        if (actor is null) return Results.Unauthorized();
        if (!actor.Has("Admin")) return Results.StatusCode(403);
        if (!input.IsValid) return Results.BadRequest();
        return await store.PrepareAsync(stationId, fingerprint,
            actor.Id, input, http.RequestAborted);
    }

    private static async Task<IResult> CancelPreparationAsync(Guid stationId, HttpContext http,
        Sessions sessions, BindingStore store)
    {
        var fingerprint = await StationCertificate.GetFingerprintAsync(http, http.RequestAborted);
        if (!http.Request.IsHttps || fingerprint is null) return Results.StatusCode(403);
        var actor = await sessions.FindAsync(http);
        if (actor is null) return Results.Unauthorized();
        if (!actor.Has("Admin")) return Results.StatusCode(403);
        return await store.CancelPreparationAsync(stationId, fingerprint,
            actor.Id, http.RequestAborted);
    }

    private static async Task<IResult> FilterAvailableAsync(Guid stationId, string[] serials, HttpContext http,
        Sessions sessions, BindingStore store)
    {
        var fingerprint = await StationCertificate.GetFingerprintAsync(http, http.RequestAborted);
        if (!http.Request.IsHttps || fingerprint is null) return Results.StatusCode(403);
        var actor = await sessions.FindAsync(http);
        if (actor is null) return Results.Unauthorized();
        if (!actor.Has("Admin")) return Results.StatusCode(403);
        if (serials.Length > 1024 || serials.Any(serial => serial is not { Length: > 0 and <= 256 }))
            return Results.BadRequest();
        return await store.FilterAvailableAsync(stationId,
            fingerprint, serials, http.RequestAborted);
    }
}
