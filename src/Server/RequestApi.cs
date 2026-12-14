using Microsoft.AspNetCore.Http.Features;

namespace FileExport.Server;

internal static class RequestApi
{
    internal static RouteGroupBuilder UserRoutes(WebApplication app, string prefix)
    {
        var group = app.MapGroup(prefix);
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var actor = await http.RequestServices.GetRequiredService<Sessions>().FindAsync(http);
            if (actor is null) return Results.Unauthorized();
            http.Items[typeof(Actor)] = actor;
            return await next(context);
        });
        return group;
    }

    internal static Actor User(HttpContext http) => (Actor)http.Items[typeof(Actor)]!;

    internal static void Map(WebApplication app)
    {
        app.MapPost("/session", (LoginRequest input, Sessions sessions, CancellationToken ct) => sessions.LoginAsync(input, ct))
            .RequireRateLimiting("credentials");
        app.MapDelete("/session", (HttpContext http, Sessions sessions) => sessions.RevokeAsync(http));
        var requests = UserRoutes(app, "/requests");
        requests.MapGet("/reviewers", (HttpContext http, RequestStore store, CancellationToken ct) =>
            store.ReviewersAsync(User(http), ct));
        requests.MapGet("/", (HttpContext http, RequestStore store, CancellationToken ct) =>
            store.ListAsync(User(http), false, ct));
        requests.MapPost("/", (HttpContext http, NewRequest input, RequestStore store, CancellationToken ct) =>
            store.CreateAsync(User(http), input, ct));
        requests.MapPut("/{id:guid}/files/{fileId:guid}", UploadAsync);
        requests.MapPost("/{id:guid}/submit", (HttpContext http, Guid id, RequestStore store, CancellationToken ct) =>
            store.ChangeAsync(User(http), id, "Submit", "", ct));
        requests.MapPost("/{id:guid}/cancel", (HttpContext http, Guid id, RequestStore store, CancellationToken ct) =>
            store.CancelAsync(User(http), id, ct));

        var reviews = UserRoutes(app, "/reviews");
        reviews.MapGet("/", (HttpContext http, RequestStore store, CancellationToken ct) =>
            store.ListAsync(User(http), true, ct));
        reviews.MapGet("/{id:guid}/files/{fileId:guid}/preview", (HttpContext http, Guid id, Guid fileId,
            RequestStore store, CancellationToken ct) => store.PreviewAsync(User(http), id, fileId, null, ct));
        reviews.MapGet("/{id:guid}/files/{fileId:guid}/preview/{page:int}", (HttpContext http, Guid id,
            Guid fileId, int page, RequestStore store, CancellationToken ct) =>
                store.PreviewAsync(User(http), id, fileId, page, ct));
        reviews.MapPost("/{id:guid}/decision", (HttpContext http, Guid id, ReviewDecision input,
            RequestStore store, CancellationToken ct) => store.ChangeAsync(User(http), id,
                input.Approve ? "Approve" : "Reject", input.Message, ct));
        var members = reviews.MapGroup("/{id:guid}/files/{fileId:guid}/members");
        members.MapGet("/", (HttpContext http, Guid id, Guid fileId, RequestStore store, CancellationToken ct) =>
            store.PreviewAsync(User(http), id, fileId, null, ct, listMembers: true));
        members.MapGet("/{member:int:min(0)}/preview", (HttpContext http, Guid id, Guid fileId, int member, RequestStore store, CancellationToken ct) =>
            store.PreviewAsync(User(http), id, fileId, null, ct, memberId: member));
        members.MapGet("/{member:int:min(0)}/preview/{page:int}", (HttpContext http, Guid id, Guid fileId, int member, int page, RequestStore store, CancellationToken ct) =>
            store.PreviewAsync(User(http), id, fileId, page, ct, memberId: member));
    }

    private static Task<IResult> UploadAsync(HttpContext http, Guid id, Guid fileId, RequestStore store)
    {
        if (!http.Request.Headers.TryGetValue("X-File-Name", out var encoded) || encoded.Count != 1)
            return Task.FromResult(Results.BadRequest("缺少文件名。"));
        // 仅文件上传接口使用流式大请求，其他接口继续使用宿主的请求大小限制。
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = null;
        var fileName = Uri.UnescapeDataString(encoded.ToString());
        return store.UploadAsync(User(http), id, fileId, fileName, http.Request.Body, http.RequestAborted);
    }
}

internal sealed record NewRequest(Guid Id, Guid ReviewerId, string Recipient, string Purpose, Guid? SupersedesId);
internal sealed record ReviewDecision(bool Approve, string Message);
internal sealed record Reviewer(Guid Id, string Login);
internal sealed record RequestView(Guid Id, string Requester, string Reviewer, string Recipient, string Purpose,
    string Status, string? Decision, DateTime CreatedAt, IReadOnlyList<RequestFileView> Files,
    Guid? SupersedesId, DateTime? CancelRequestedAt);
internal sealed record RequestFileView(Guid Id, string Name, long Length, string ScanStatus, string? ScanMessage,
    string? Findings, int PreviewPages, bool HasPreview, IReadOnlyList<Finding> FileNameFindings, bool HasMembers);
