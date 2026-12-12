using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;

namespace AudioSPAnalog;

public sealed record RecorderSettings(
    string DeviceId = "",
    string OutputFolder = "recordings",
    string Format = "WAV",
    int SampleRate = 16000,
    int Bits = 16,
    int Mp3BitrateKbps = 64,
    double ThresholdDb = -38,
    double SilenceSeconds = 2,
    double MaxFileMinutes = 0,
    int PreRollMs = 300,
    string Mode = "clips")
{
    private static readonly int[] SampleRates = { 8000, 11025, 16000, 22050, 24000, 32000, 44100, 48000, 88200, 96000, 176400, 192000 };

    public static string? Validate(RecorderSettings settings)
    {
        if (settings is null) return "Настройки не переданы.";
        if (settings.DeviceId is null) return "Идентификатор аудиоустройства не может быть пустым значением.";
        if (string.IsNullOrWhiteSpace(settings.OutputFolder)) return "Укажите папку записей.";
        if (settings.OutputFolder.Length > 4096) return "Путь к папке записей слишком длинный.";
        if (settings.OutputFolder.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return "Путь к папке записей содержит недопустимые символы.";
        if (!Array.Exists(SampleRates, rate => rate == settings.SampleRate)) return "Выберите поддерживаемую частоту дискретизации.";
        if (settings.Bits != 16) return "Поддерживается только разрядность 16 бит.";
        if (!string.Equals(settings.Format, "WAV", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(settings.Format, "MP3", StringComparison.OrdinalIgnoreCase))
            return "Формат файла должен быть WAV или MP3.";
        if (!string.Equals(settings.Mode, "clips", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(settings.Mode, "continuous", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(settings.Mode, "interval", StringComparison.OrdinalIgnoreCase))
            return "Неизвестный режим записи.";
        if (!double.IsFinite(settings.ThresholdDb) || settings.ThresholdDb is < -100 or > 0)
            return "Порог должен быть от −100 до 0 dB.";
        if (!double.IsFinite(settings.SilenceSeconds) || settings.SilenceSeconds is < 0 or > 60)
            return "Пауза должна быть от 0 до 60 секунд.";
        if (!double.IsFinite(settings.MaxFileMinutes) || settings.MaxFileMinutes is < 0 or > 1440)
            return "Максимальная длина файла должна быть от 0 до 1440 минут.";
        if (settings.PreRollMs is < 0 or > 10000) return "Предзапись должна быть от 0 до 10 000 мс.";
        if (settings.Mp3BitrateKbps is < 32 or > 320) return "Битрейт MP3 должен быть от 32 до 320 кбит/с.";
        return null;
    }

    public string? Validate() => Validate(this);

    public RecorderSettings Normalize() => this with
    {
        DeviceId = DeviceId.Trim(),
        OutputFolder = OutputFolder.Trim(),
        Format = Format.Trim().ToUpperInvariant(),
        Mode = Mode.Trim().ToLowerInvariant()
    };
}

public sealed record DeviceInfo(string Id, string Name);
public sealed record RecorderStatus(bool Running, bool Recording, double LevelDb, string Message, string? CurrentFile, long ClipsSaved);

public sealed class AppState
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly object gate = new();
    private readonly string configPath = Path.Combine(DataRoot, "config.json");

    public static string DataRoot { get; } = ResolveDataRoot();

    public RecorderSettings Settings { get; private set; }
    public RecorderStatus Status { get; set; } = new(false, false, -100, "Ожидание", null, 0);

    public AppState()
    {
        try
        {
            var loaded = JsonSerializer.Deserialize<RecorderSettings>(File.ReadAllText(configPath));
            Settings = loaded is not null && RecorderSettings.Validate(loaded) is null ? loaded.Normalize() : new RecorderSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            Settings = new RecorderSettings();
        }
    }

    public void Update(RecorderSettings settings)
    {
        var normalized = settings.Normalize();
        lock (gate)
        {
            Directory.CreateDirectory(DataRoot);
            string temporary = configPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(normalized, JsonOptions));
            File.Move(temporary, configPath, overwrite: true);
            Settings = normalized;
        }
    }

    public static string ResolveOutputFolder(RecorderSettings settings) =>
        Path.IsPathRooted(settings.OutputFolder)
            ? Path.GetFullPath(settings.OutputFolder)
            : Path.GetFullPath(Path.Combine(DataRoot, settings.OutputFolder));

    private static string ResolveDataRoot()
    {
        string configured = Environment.GetEnvironmentVariable("AUDIOSP_DATA_DIR") ?? "";
        if (string.IsNullOrWhiteSpace(configured)) return AppContext.BaseDirectory;
        return Path.GetFullPath(configured.Trim());
    }
}

/// <summary>Owns FFmpeg capture, VOX state (via <see cref="PcmRecordingSession"/>) and the MP3 queue.</summary>
public sealed class AudioRecorder(AppState state, ILogger<AudioRecorder> logger) : BackgroundService
{
    private sealed record ConversionJob(string WavPath, int BitrateKbps);

    private readonly object gate = new();
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly Channel<ConversionJob> conversions = Channel.CreateBounded<ConversionJob>(
        new BoundedChannelOptions(8) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private OwnedAudioProcess? process;
    private PcmRecordingSession? session;
    private Task? pumpTask;
    private bool stopRequested;
    private string idleMessage = "Ожидание";
    private long completedClips;

    public static Task<IReadOnlyList<DeviceInfo>> GetDevicesAsync(CancellationToken ct) => AudioCapture.GetDevicesAsync(ct);

    public async Task StartRecordingAsync(CancellationToken ct)
    {
        await lifecycle.WaitAsync(ct);
        try
        {
            RecorderSettings settings;
            lock (gate)
            {
                if (process is not null) throw new InvalidOperationException("Запись уже запущена. Сначала остановите её.");
                settings = state.Settings;
            }
            if (RecorderSettings.Validate(settings) is { } error) throw new ArgumentException(error, nameof(settings));

            string ffmpeg = AudioCapture.ResolveFfmpeg();
            var newSession = new PcmRecordingSession(settings, AppState.ResolveOutputFolder(settings), OnFileFinalized);
            OwnedAudioProcess? owned = null;
            try
            {
                owned = await AudioCapture.StartAsync(ffmpeg, settings, ct);
                lock (gate)
                {
                    process = owned;
                    session = newSession;
                    stopRequested = false;
                    idleMessage = "Слушаю вход";
                    pumpTask = Task.Run(() => PumpAsync(owned, newSession), CancellationToken.None);
                }
            }
            catch
            {
                owned?.Dispose();
                try { newSession.Dispose(); }
                catch (Exception ex) { logger.LogError(ex, "Could not close the audio session after a failed start"); }
                throw;
            }
            logger.LogInformation("Recording started: {Device}, {Mode}, {Rate} Hz", settings.DeviceId, settings.Mode, settings.SampleRate);
            PublishStatus();
        }
        finally { lifecycle.Release(); }
    }

    public async Task StopRecordingAsync(CancellationToken ct)
    {
        await lifecycle.WaitAsync(ct);
        try
        {
            OwnedAudioProcess? owned;
            PcmRecordingSession? finished;
            Task? pump;
            lock (gate)
            {
                owned = process;
                finished = session;
                pump = pumpTask;
                if (owned is null)
                {
                    idleMessage = "Остановлено";
                    PublishStatus();
                    return;
                }
                stopRequested = true;
                process = null;
                session = null;
                pumpTask = null;
            }

            owned.Kill();
            if (pump is not null)
            {
                try { await pump.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None); }
                catch (TimeoutException) { logger.LogWarning("The capture reader did not stop within 10 seconds"); }
                catch (Exception ex) { logger.LogError(ex, "The capture reader failed while stopping"); }
            }
            await owned.FinishAsync();
            owned.Dispose();
            if (finished is not null)
            {
                try { finished.Dispose(); }
                catch (Exception ex) { logger.LogError(ex, "Could not finalize the last recording"); }
                lock (gate) completedClips += finished.ClipsSaved;
            }
            lock (gate) idleMessage = "Остановлено";
            logger.LogInformation("Recording stopped");
            PublishStatus();
        }
        finally { lifecycle.Release(); }
    }

    private async Task PumpAsync(OwnedAudioProcess owned, PcmRecordingSession target)
    {
        Exception? failure = null;
        try
        {
            var stream = owned.Process.StandardOutput.BaseStream;
            byte[] buffer = new byte[64 * 1024];
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(), CancellationToken.None).ConfigureAwait(false);
                if (read == 0) break;
                target.Process(buffer.AsSpan(0, read));
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            failure = ex;
        }
        catch (Exception ex)
        {
            failure = ex;
            logger.LogError(ex, "Audio capture reader failed");
        }
        await FinishSessionAsync(owned, target, failure);
    }

    private async Task FinishSessionAsync(OwnedAudioProcess owned, PcmRecordingSession target, Exception? failure)
    {
        bool unexpected;
        lock (gate)
        {
            if (process != owned) return; // StopRecordingAsync already owns the cleanup.
            process = null;
            session = null;
            pumpTask = null;
            unexpected = !stopRequested;
            stopRequested = false;
        }

        await owned.FinishAsync();
        string diagnostics = owned.Diagnostics;
        owned.Dispose();
        long clips = 0;
        try { target.Dispose(); clips = target.ClipsSaved; }
        catch (Exception ex) { logger.LogError(ex, "Could not finalize the last recording"); }
        lock (gate) completedClips += clips;

        if (unexpected)
        {
            string detail = failure?.Message ?? Describe(diagnostics);
            lock (gate) idleMessage = detail.Length > 0 ? "Захват прерван: " + detail : "Захват прерван.";
            logger.LogError("Audio capture ended unexpectedly: {Failure} {Diagnostics}", failure?.Message, diagnostics);
        }
        PublishStatus();
    }

    private void OnFileFinalized(string path, RecorderSettings settings)
    {
        if (!string.Equals(settings.Format, "MP3", StringComparison.OrdinalIgnoreCase)) return;
        if (!conversions.Writer.TryWrite(new ConversionJob(path, settings.Mp3BitrateKbps)))
        {
            logger.LogWarning("MP3 queue is full; keeping complete WAV file {Path}", path);
        }
    }

    private void PublishStatus()
    {
        RecorderStatus next;
        lock (gate)
        {
            var active = session;
            if (active is null || process is null)
            {
                next = new(false, false, -100, idleMessage, null, completedClips);
            }
            else
            {
                bool recording = active.Recording;
                next = new(true, recording, Math.Round(active.LevelDb, 1),
                    recording ? "Запись" : "Ожидание сигнала", active.CurrentFile, completedClips + active.ClipsSaved);
            }
        }
        state.Status = next;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Task converter = ConvertLoopAsync(stoppingToken);
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                PublishStatus();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            conversions.Writer.TryComplete();
            try { await converter.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None); }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
        }
    }

    private async Task ConvertLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var job in conversions.Reader.ReadAllAsync(ct))
            {
                string output = Path.ChangeExtension(job.WavPath, ".mp3");
                string part = output + ".part";
                try
                {
                    string ffmpeg = AudioCapture.ResolveFfmpeg();
                    var args = new[]
                    {
                        "-hide_banner", "-nostdin", "-loglevel", "error", "-y",
                        "-i", job.WavPath, "-codec:a", "libmp3lame",
                        "-b:a", job.BitrateKbps.ToString(CultureInfo.InvariantCulture) + "k",
                        "-f", "mp3", part
                    };
                    var result = await AudioCapture.RunAsync(ffmpeg, args, TimeSpan.FromMinutes(5), ct);
                    if (result.ExitCode != 0 || !File.Exists(part))
                        throw new InvalidOperationException("FFmpeg exited with code " + result.ExitCode + ". " + result.Stderr);
                    File.Move(part, output, overwrite: true);
                    File.Delete(job.WavPath);
                    logger.LogInformation("Converted {Wav} to MP3", job.WavPath);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    TryDelete(part);
                    return;
                }
                catch (Exception ex)
                {
                    TryDelete(part);
                    logger.LogError(ex, "MP3 conversion failed; the WAV file was kept: {Wav}", job.WavPath);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogError(ex, "MP3 conversion queue stopped");
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string Describe(string diagnostics)
    {
        var lines = diagnostics.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Length > 0 &&
                !line.StartsWith("Guessed", StringComparison.OrdinalIgnoreCase) &&
                !line.Contains("Press [q]", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        // Prefer the backend's specific explanation over FFmpeg's generic trailing summary.
        foreach (string line in lines.Reverse())
        {
            if (line.Contains("Could not find", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("No such", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Invalid argument", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Device or resource busy", StringComparison.OrdinalIgnoreCase))
                return Explain(line);
        }
        string last = lines.Length > 0 ? lines[^1] : "";
        return last.Length > 300 ? last[^300..] : last;
    }

    private static string Explain(string line)
    {
        if (line.Contains("audio only device", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("No such device", StringComparison.OrdinalIgnoreCase))
            return "Аудиоустройство не найдено. Обновите список устройств и выберите его снова.";
        if (line.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
            return "Нет доступа к аудиоустройству. Проверьте разрешения системы.";
        if (line.Contains("Device or resource busy", StringComparison.OrdinalIgnoreCase))
            return "Аудиоустройство занято другой программой. Закройте её и попробуйте снова.";
        if (line.Contains("Invalid argument", StringComparison.OrdinalIgnoreCase))
            return "Аудиоустройство отклонило параметры захвата. Выберите другое устройство или частоту дискретизации.";
        return line.Length > 300 ? line[^300..] : line;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        try { await StopRecordingAsync(cancellationToken); }
        catch (Exception ex) { logger.LogError(ex, "Could not stop recording cleanly during shutdown"); }
        await base.StopAsync(cancellationToken);
    }
}
