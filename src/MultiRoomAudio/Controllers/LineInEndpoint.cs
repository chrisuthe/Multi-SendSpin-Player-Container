using MultiRoomAudio.Audio.PulseAudio;
using MultiRoomAudio.Models;
using MultiRoomAudio.Services;

namespace MultiRoomAudio.Controllers;

internal static class LineInEndpoint
{
    internal record CreateRequest(string Name, string Device, string? Server);

    internal static void MapLineInEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/line-ins").WithTags("Line-in");
        group.MapGet("/devices", (EnvironmentService env, CancellationToken ct) =>
            LineInCapture.DevicesAsync(env.IsMockHardware, ct));
        group.MapGet("/", async (LineInService service, HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            return await service.ListAsync();
        });
        group.MapPost("/", async (CreateRequest request, LineInService service, EnvironmentService env, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 64 ||
                request.Name.Any(char.IsControl) || request.Server != null &&
                (!Uri.TryCreate(request.Server, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("ws" or "wss") || uri.UserInfo.Length != 0))
                return Results.BadRequest(new ErrorResponse(false, "Enter a name and a valid Sendspin server URL or leave the URL blank."));
            if (!(await LineInCapture.DevicesAsync(env.IsMockHardware, ct)).Any(d => d.Id == request.Device))
                return Results.BadRequest(new ErrorResponse(false, "Input unavailable. Refresh the input list."));
            return await service.AddAsync(request.Name.Trim(), request.Device, request.Server)
                ? Results.Ok(new { success = true })
                : Results.Conflict(new ErrorResponse(false, "That name or input is already in use."));
        });
        group.MapPost("/{id:guid}/pair", async (Guid id, LineInService service) =>
            await service.OpenWindowAsync(id) ? Results.NoContent() : Results.NotFound());
        group.MapDelete("/{id:guid}", async (Guid id, LineInService service) =>
            await service.DeleteAsync(id) ? Results.NoContent() : Results.NotFound());
    }
}
