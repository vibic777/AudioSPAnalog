using System.Net;
using System.Security.Cryptography;
using AudioSPAnalog;

var portText = Environment.GetEnvironmentVariable("AUDIOSP_PORT") ?? "8787";
if (!int.TryParse(portText, out var port) || port is < 1 or > 65535)
    throw new InvalidOperationException("AUDIOSP_PORT must be a valid TCP port.");

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
});
if (OperatingSystem.IsWindows())
    builder.Host.UseWindowsService(options => options.ServiceName = "AudioSPAnalog");
builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = 16 * 1024;
    options.Listen(IPAddress.Loopback, port);
});
builder.Services.AddSingleton<AppState>();
builder.Services.AddSingleton<AudioRecorder>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AudioRecorder>());
var app = builder.Build();
var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
var commands = new SemaphoreSlim(1, 1);

app.Use(async (context, next) =>
{
    var request = context.Request;
    var response = context.Response;
    response.Headers["X-Content-Type-Options"] = "nosniff";
    response.Headers["Referrer-Policy"] = "no-referrer";
    response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self'; media-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    response.Headers["X-Frame-Options"] = "DENY";
    if (context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote) ||
        request.Host.Host is not ("127.0.0.1" or "localhost") ||
        (request.Host.Port ?? 80) != port)
    {
        response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    if (request.Path.StartsWithSegments("/api"))
    {
        response.Headers.CacheControl = "no-store";
        var origin = request.Headers.Origin.ToString();
        if (request.Headers["Sec-Fetch-Site"] == "cross-site" ||
            (origin.Length > 0 && origin != $"http://{request.Host}"))
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            await response.WriteAsJsonAsync(new { error = "Доступ разрешён только из локальной панели приложения." });
            return;
        }
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
        {
            if (!CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.UTF8.GetBytes(request.Headers["X-AudioSP-Token"].ToString()),
                    System.Text.Encoding.UTF8.GetBytes(token)))
            {
                response.StatusCode = StatusCodes.Status403Forbidden;
                await response.WriteAsJsonAsync(new { error = "Сессия панели устарела. Обновите страницу и повторите действие." });
                return;
            }
            if (HttpMethods.IsPut(request.Method) && !request.HasJsonContentType())
            {
                response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
                await response.WriteAsJsonAsync(new { error = "Ожидается JSON с настройками." });
                return;
            }
        }
    }
    try
    {
        await next(context);
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
    catch (Exception ex) when (!response.HasStarted)
    {
        app.Logger.LogError(ex, "Request {Method} {Path} failed", request.Method, request.Path);
        response.StatusCode = ex switch
        {
            BadHttpRequestException bad => bad.StatusCode,
            ArgumentException => StatusCodes.Status400BadRequest,
            InvalidOperationException => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status503ServiceUnavailable
        };
        var message = ex switch
        {
            BadHttpRequestException => "Некорректный запрос. Проверьте значения настроек.",
            ArgumentException or InvalidOperationException => ex.Message,
            UnauthorizedAccessException => "Нет доступа к папке или аудиоустройству. Проверьте разрешения.",
            IOException => "Ошибка чтения или записи. Проверьте доступность папки и свободное место.",
            _ => "Операция не выполнена. Проверьте аудиоустройство и установку FFmpeg; подробности в журнале приложения."
        };
        await response.WriteAsJsonAsync(new { error = message });
    }
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/api/status", (AppState state) => Results.Ok(new
{
    settings = state.Settings,
    status = state.Status,
    token,
    platform = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux"
}));
app.MapGet("/api/devices", async (CancellationToken ct) => Results.Ok(await AudioRecorder.GetDevicesAsync(ct)));
app.MapPost("/api/start", async (AppState state, AudioRecorder recorder, CancellationToken ct) =>
{
    await commands.WaitAsync(ct);
    try
    {
        await recorder.StartRecordingAsync(ct);
        return Results.Ok(state.Status);
    }
    finally { commands.Release(); }
});
app.MapPost("/api/stop", async (AppState state, AudioRecorder recorder, CancellationToken ct) =>
{
    await commands.WaitAsync(ct);
    try
    {
        await recorder.StopRecordingAsync(ct);
        return Results.Ok(state.Status);
    }
    finally { commands.Release(); }
});
app.MapPut("/api/settings", async (RecorderSettings settings, AppState state, CancellationToken ct) =>
{
    await commands.WaitAsync(ct);
    try
    {
        if (state.Status.Running)
            return Results.Conflict(new { error = "Остановите запись перед изменением настроек." });
        if (settings.Validate() is { } error)
            return Results.BadRequest(new { error });
        state.Update(settings);
        return Results.Ok(state.Settings);
    }
    finally { commands.Release(); }
});
app.MapGet("/api/recordings", (AppState state) =>
{
    var folder = AppState.ResolveOutputFolder(state.Settings);
    if (!Directory.Exists(folder)) return Results.Ok(new { files = Array.Empty<object>(), truncated = false });
    var newest = new PriorityQueue<FileInfo, (DateTime, string)>();
    var count = 0;
    foreach (var file in new DirectoryInfo(folder).EnumerateFiles())
    {
        if (!IsRecording(file.Name) || (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
        newest.Enqueue(file, (file.LastWriteTimeUtc, file.Name));
        if (newest.Count > 200) newest.Dequeue();
        count++;
    }
    var files = newest.UnorderedItems.Select(item => item.Element)
        .OrderByDescending(file => file.LastWriteTimeUtc).ThenBy(file => file.Name)
        .Select(file => new { name = file.Name, size = file.Length, modifiedUtc = file.LastWriteTimeUtc,
            url = "/api/recordings/" + Uri.EscapeDataString(file.Name) }).ToArray();
    return Results.Ok(new { files, truncated = count > 200 });
});
app.MapGet("/api/recordings/{name}", (string name, AppState state) =>
{
    if (!IsRecording(name)) return Results.BadRequest(new { error = "Недопустимое имя записи." });
    var path = Path.Combine(AppState.ResolveOutputFolder(state.Settings), name);
    if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        return Results.NotFound(new { error = "Запись не найдена. Обновите архив." });
    var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
        64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
    return Results.Stream(stream, name.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) ? "audio/mpeg" : "audio/wav",
        enableRangeProcessing: true, lastModified: File.GetLastWriteTimeUtc(path));
});
app.Run();

static bool IsRecording(string name) => name.Length is > 0 and <= 255 &&
    !name.Any(ch => char.IsControl(ch) || ch is '/' or '\\' or ':' || Path.GetInvalidFileNameChars().Contains(ch)) &&
    name == Path.GetFileName(name) &&
    (name.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase));
