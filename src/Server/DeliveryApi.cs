
namespace FileExport.Server;

internal static class DeliveryApi
{
    internal static void Map(WebApplication app)
    {
        var exports = RequestApi.UserRoutes(app, "/exports");
        exports.MapGet("/mine", (HttpContext http, DeliveryStore store, CancellationToken ct) =>
            store.MineAsync(RequestApi.User(http), ct));

        var station = app.MapGroup("/stations/{stationId:guid}");
        station.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var fingerprint = await StationCertificate.GetFingerprintAsync(http, http.RequestAborted);
            if (fingerprint is null) return Results.StatusCode(403);
            var id = Guid.Parse(http.Request.RouteValues["stationId"]!.ToString()!);
            http.Items[typeof(StationIdentity)] = new StationIdentity(id, fingerprint);
            return await next(context);
        });
        station.MapPost("/exports", async (HttpContext http, ClaimRequest input, Sessions sessions,
            DeliveryStore store, CancellationToken ct) =>
        {
            var actor = await sessions.FindAsync(http);
            return actor is { } user && user.Has("Applicant")
                ? await store.ClaimAsync(Station(http), user, input, ct) : Results.Unauthorized();
        });
        station.MapGet("/exports/{job:guid}/files/{file:guid}", (HttpContext http, Guid job, Guid file,
            DeliveryStore store, CancellationToken ct) => store.ContentAsync(Station(http), job, file, ct));
        station.MapPost("/exports/{job:guid}/events", (HttpContext http, Guid job, DeliveryEvent input,
            DeliveryStore store, CancellationToken ct) => store.EventAsync(Station(http), job, input, ct));
        station.MapPost("/returns/{job:guid}", (HttpContext http, Guid job, ReturnEvent input,
            DeliveryStore store, CancellationToken ct) => store.ReturnAsync(Station(http), job, input, ct));
    }

    private static StationIdentity Station(HttpContext http) => (StationIdentity)http.Items[typeof(StationIdentity)]!;
}

internal sealed record StationIdentity(Guid Id, string Fingerprint);
internal sealed record ClaimRequest(Guid JobId, Guid RequestId, Guid BindingId, string DeviceInstanceId, string HardwareSerial,
    Guid[]? RequestIds = null, Guid[]? JobIds = null);
internal sealed record DeliveryFile(Guid Id, string Name, long Length, string Sha256);
internal sealed record DeliveryEvent(string Action, Guid? FileId);
internal sealed record ReturnEvent(Guid BindingId, string DeviceInstanceId, string HardwareSerial, string Action);
internal sealed record ExportSummary(Guid Id, string Recipient, string Purpose, DateTime CreatedAt, string Number);
