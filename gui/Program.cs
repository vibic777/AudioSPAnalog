using System.Text.Json;
using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using System.Reflection;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace AudioSPAnalog.Gui;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        var args = Environment.GetCommandLineArgs().Skip(1).ToArray();
        var configPath = GetConfigPath(args);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => AppLogger.Write(AppLogLevel.Critical, "Unhandled application exception", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { AppLogger.Write(AppLogLevel.Error, "Unobserved task exception", e.Exception); e.SetObserved(); };
        if (args.Any(a => a.Equals("--service", StringComparison.OrdinalIgnoreCase)))
        {
            using var host = Host.CreateDefaultBuilder(args)
                .UseWindowsService(options => options.ServiceName = "AudioSPAnalog")
                .ConfigureServices(services => services.AddHostedService(_ => new HeadlessRecorder(configPath)))
                .Build();
            host.Run();
            return;
        }
        ApplicationConfiguration.Initialize();
        try { Application.Run(new RecorderForm(configPath)); }
        finally { Mp3ConversionWorker.DrainAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult(); }
    }

    private static string GetConfigPath(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
            if (args[i].Equals("--config", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return Path.GetFullPath(args[i + 1]);
        return Path.Combine(AppContext.BaseDirectory, "config.json");
    }
}

internal sealed class RecorderSettings
{
    public string DeviceId { get; set; } = "";
    public string OutputFolder { get; set; } = "recordings";
    public string Format { get; set; } = "WAV";
    public string Mode { get; set; } = "clips";
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public double ThresholdDb { get; set; } = -50;
    public double SilenceSeconds { get; set; } = 2;
    public int PreRollMs { get; set; } = 300;
    public double MaxFileMinutes { get; set; } = 4;
    public int Mp3BitrateKbps { get; set; } = 128;
    public bool StartMinimized { get; set; }
    public bool MinimizeOnClose { get; set; } = true;
    public bool LoggingEnabled { get; set; }
    public string LogFilePath { get; set; } = "AudioSPAnalog.log";
    public string[] LogLevels { get; set; } = ["Trace", "Debug", "Information", "Warning", "Error", "Critical", "Audit"];

    public void Validate()
    {
        static void Check(bool valid, string message) { if (!valid) throw new InvalidDataException("Invalid recorder profile: " + message); }
        Check(DeviceId != null, "DeviceId must not be null.");
        Check(!string.IsNullOrWhiteSpace(OutputFolder), "OutputFolder must not be empty.");
        Check(Format is "WAV" or "MP3", "Format must be WAV or MP3.");
        Check(Mode is "clips" or "continuous" or "intervals", "Mode must be clips, continuous or intervals.");
        Check(double.IsFinite(ThresholdDb) && ThresholdDb >= -70 && ThresholdDb <= -5, "ThresholdDb must be between -70 and -5.");
        Check(double.IsFinite(SilenceSeconds) && SilenceSeconds >= 1 && SilenceSeconds <= 60, "SilenceSeconds must be between 1 and 60.");
        Check(PreRollMs >= 0 && PreRollMs <= 5000, "PreRollMs must be between 0 and 5000.");
        Check(double.IsFinite(MaxFileMinutes) && MaxFileMinutes >= 0 && MaxFileMinutes <= 1440, "MaxFileMinutes must be between 0 and 1440.");
        Check(Mp3BitrateKbps >= 32 && Mp3BitrateKbps <= 320, "Mp3BitrateKbps must be between 32 and 320.");
        Check(!string.IsNullOrWhiteSpace(LogFilePath), "LogFilePath must not be empty.");
        Check(LogLevels != null && LogLevels.All(x => x != null && Enum.GetNames<AppLogLevel>().Contains(x, StringComparer.OrdinalIgnoreCase)), "LogLevels must be an array of valid level names.");
    }

    public RecorderSettings Snapshot()
    {
        Validate();
        var copy = (RecorderSettings)MemberwiseClone();
        copy.LogLevels = (string[])LogLevels.Clone();
        return copy;
    }

    public static RecorderSettings Load(string path)
    {
        var result = JsonSerializer.Deserialize<RecorderSettings>(File.ReadAllText(path))
            ?? throw new InvalidDataException("Recorder profile must be a JSON object: " + path);
        result.Validate();
        return result;
    }

    public static string ResolveOutput(string profilePath, string outputFolder) =>
        Path.GetFullPath(outputFolder, Path.GetDirectoryName(Path.GetFullPath(profilePath))!);

    public void Save(string path)
    {
        Validate();
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, this, new JsonSerializerOptions { WriteIndented = true });
                stream.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally { try { File.Delete(temporary); } catch { } }
    }
}

internal enum AppLogLevel { Trace, Debug, Information, Warning, Error, Critical, Audit }

internal static class AppLogger
{
    private static readonly object Gate = new();
    private static RecorderSettings settings = new();
    private static string configPath = Path.Combine(AppContext.BaseDirectory, "config.json");
    public static void Configure(RecorderSettings value, string profilePath) { lock (Gate) { settings = value; configPath = profilePath; } }
    public static void Write(AppLogLevel level, string message, Exception? error = null)
    {
        lock (Gate)
        {
            if (!settings.LoggingEnabled || !settings.LogLevels.Contains(level.ToString(), StringComparer.OrdinalIgnoreCase)) return;
            try
            {
                var path = string.IsNullOrWhiteSpace(settings.LogFilePath) ? "AudioSPAnalog.log" : settings.LogFilePath;
                if (!Path.IsPathRooted(path)) path = Path.Combine(AppContext.BaseDirectory, path);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                var entry = new { time = DateTimeOffset.Now, level = level.ToString(), message, exception = error?.ToString() };
                File.AppendAllText(path, JsonSerializer.Serialize(entry) + Environment.NewLine);
            }
            catch { /* Logging must not interrupt audio capture. */ }
        }
    }
}

internal static class FfmpegRuntime
{
    private const string ResourceName = "AudioSPAnalog.Gui.ffmpeg.exe";
    private static readonly object Gate = new();
    private static readonly Lazy<byte[]> ResourceHash = new(() =>
    {
        using var resource = OpenResource();
        return SHA256.HashData(resource);
    });
    private static Stream OpenResource() => Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
        ?? throw new FileNotFoundException("FFmpeg was not embedded in this build.");
    private static bool MatchesResource(string path)
    {
        if (!File.Exists(path)) return false;
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(input), ResourceHash.Value);
    }
    public static string GetExecutablePath()
    {
        lock (Gate)
        {
            var cache = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(cache)) throw new IOException("The current account has no LocalApplicationData directory for FFmpeg.");
            var directory = Path.Combine(cache, "AudioSPAnalog", "ffmpeg", Convert.ToHexString(ResourceHash.Value));
            Directory.CreateDirectory(directory);
            var target = Path.Combine(directory, "ffmpeg.exe");
            // Check the contents on every use, including cached executables of the same length.
            if (!MatchesResource(target))
            {
                var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var resource = OpenResource())
                    using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) resource.CopyTo(output);
                    if (!MatchesResource(temporary)) throw new IOException("Bundled FFmpeg cache failed SHA256 verification.");
                    File.Move(temporary, target, true);
                }
                finally { try { File.Delete(temporary); } catch { } }
            }
            if (!MatchesResource(target)) throw new IOException("FFmpeg executable failed SHA256 verification.");
            return target;
        }
    }
}

// One bounded, nonblocking conversion queue for both the GUI and the hosted recorder.
internal static class Mp3ConversionWorker
{
    private sealed record Job(string Wav, int Bitrate);
    private static readonly Channel<Job> Jobs = Channel.CreateBounded<Job>(new BoundedChannelOptions(16)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.Wait, AllowSynchronousContinuations = false
    });
    private static readonly CancellationTokenSource Abort = new();
    private static readonly Task Worker = Task.Run(RunAsync);
    public static event Action<string>? Failed;

    public static void Enqueue(string wav, int bitrate)
    {
        if (!Jobs.Writer.TryWrite(new Job(wav, bitrate)))
            Report("MP3 conversion queue is full or closed; WAV retained: " + wav);
    }

    private static void Report(string message, Exception? error = null)
    {
        AppLogger.Write(AppLogLevel.Error, message, error);
        try { Console.Error.WriteLine(message + (error == null ? "" : " — " + error.Message)); } catch { }
        try { Failed?.Invoke(message); } catch (Exception ex) { AppLogger.Write(AppLogLevel.Warning, "Conversion error notification failed", ex); }
    }

    private static async Task RunAsync()
    {
        try
        {
            await foreach (var job in Jobs.Reader.ReadAllAsync(Abort.Token).ConfigureAwait(false))
            {
                try { await ConvertAsync(job, Abort.Token).ConfigureAwait(false); }
                catch (Exception ex) { Report("MP3 conversion failed; WAV retained: " + job.Wav, ex); }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            while (Jobs.Reader.TryRead(out var job)) Report("Shutdown interrupted MP3 conversion; WAV retained: " + job.Wav);
        }
    }

    private static async Task<string> ReadErrorAsync(StreamReader reader, CancellationToken token)
    {
        var text = new StringBuilder();
        var buffer = new char[2048];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            // Keep draining the pipe even after the diagnostic limit to avoid blocking FFmpeg.
            var keep = Math.Min(count, 16384 - text.Length);
            if (keep > 0) text.Append(buffer, 0, keep);
        }
        return text.ToString();
    }

    private static async Task ConvertAsync(Job job, CancellationToken cancellationToken)
    {
        var mp3 = Path.ChangeExtension(job.Wav, ".mp3");
        var temporary = mp3 + ".part";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(FfmpegRuntime.GetExecutablePath())
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true
        };
        foreach (var arg in new[] { "-nostdin", "-y", "-hide_banner", "-loglevel", "error", "-i", job.Wav,
            "-codec:a", "libmp3lame", "-b:a", $"{job.Bitrate}k", "-f", "mp3", temporary }) process.StartInfo.ArgumentList.Add(arg);
        Task<string>? stderr = null;
        var started = false;
        try
        {
            timeout.Token.ThrowIfCancellationRequested();
            started = process.Start();
            if (!started) throw new IOException("FFmpeg did not start.");
            stderr = ReadErrorAsync(process.StandardError, timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var diagnostic = await stderr.WaitAsync(timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0 || !File.Exists(temporary) || new FileInfo(temporary).Length == 0)
                throw new IOException($"FFmpeg exit code {process.ExitCode}; {diagnostic}");
            File.Move(temporary, mp3); // Same directory, no overwrite: only publish a verified result.
            File.Delete(job.Wav);
            AppLogger.Write(AppLogLevel.Information, "MP3 conversion completed: " + mp3);
        }
        finally
        {
            if (started)
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch (Exception ex) { AppLogger.Write(AppLogLevel.Warning, "Could not reap FFmpeg process", ex); }
            }
            timeout.Cancel();
            if (stderr != null)
            {
                try { await stderr.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
                catch (Exception) { /* Observe cancellation/read errors; WAV is retained on failure. */ }
            }
            try { File.Delete(temporary); } catch (Exception ex) { AppLogger.Write(AppLogLevel.Warning, "Could not remove partial MP3: " + temporary, ex); }
        }
    }

    public static async Task DrainAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Jobs.Writer.TryComplete();
        try { await Worker.WaitAsync(timeout, cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            Report("MP3 shutdown drain timed out or was cancelled; unfinished WAV files are retained.");
            Abort.Cancel();
            try { await Worker.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false); }
            catch (TimeoutException) { Report("MP3 worker is still exiting; source WAV files are retained."); }
        }
    }
}

// Called only while CaptureController's private gate is held. All writing, including
// pre-roll and short tails, goes through the same frame-aligned, nonrecursive splitter.
internal sealed class RecordingFiles
{
    private readonly RecorderSettings settings;
    private readonly WaveFormat format;
    private readonly string directory;
    private readonly long maxFrames;
    private readonly long preLimit;
    private readonly long silenceLimit;
    private readonly PcmBuffer pre = new();
    private readonly PcmBuffer tail = new();
    private WaveFileWriter? writer;
    private long writtenFrames;
    private long silentBytes;
    private bool fileHealthy = true;
    private bool failed;
    public bool SignalActive { get; private set; }
    public bool IntervalStarted { get; private set; }
    public bool HasWriter => writer != null;
    public string? ActiveFile { get; private set; }
    public long Saved { get; private set; }

    public RecordingFiles(RecorderSettings settings, string profilePath, WaveFormat format)
    {
        this.settings = settings;
        this.format = format;
        if (format.BlockAlign <= 0 || format.AverageBytesPerSecond <= 0)
            throw new InvalidDataException("Invalid capture PCM frame size or sample rate.");
        directory = RecorderSettings.ResolveOutput(profilePath, settings.OutputFolder);
        Directory.CreateDirectory(directory);
        // Leave room for RIFF/WAVE headers, including extensible-format chunks.
        var riffFrames = (uint.MaxValue - 4096L) / format.BlockAlign;
        maxFrames = settings.MaxFileMinutes <= 0 ? riffFrames : Math.Min(riffFrames,
            Math.Max(1L, (long)Math.Floor(settings.MaxFileMinutes * 60 * format.AverageBytesPerSecond / format.BlockAlign)));
        preLimit = (long)format.AverageBytesPerSecond * settings.PreRollMs / 1000 / format.BlockAlign * format.BlockAlign;
        silenceLimit = Math.Max(1L, (long)Math.Ceiling(settings.SilenceSeconds * format.AverageBytesPerSecond / format.BlockAlign)) * format.BlockAlign;
    }

    public void Process(byte[] data, int count, bool signal)
    {
        try { ProcessCore(data, count, signal); }
        catch { failed = true; throw; }
    }

    private void ProcessCore(byte[] data, int count, bool signal)
    {
        if (count <= 0) return;
        if (count > data.Length || count % format.BlockAlign != 0) throw new InvalidDataException("Capture returned an incomplete PCM frame.");
        if (settings.Mode == "intervals")
        {
            if (!IntervalStarted)
            {
                if (!signal) { pre.Add(data, count, preLimit); return; }
                IntervalStarted = true;
                pre.Flush(Write);
            }
            SignalActive = signal;
            Write(data, 0, count); // After the first signal intervals include all silence.
            return;
        }
        if (signal)
        {
            silentBytes = 0;
            if (!SignalActive) { SignalActive = true; pre.Flush(Write); }
            tail.Flush(Write);
            Write(data, 0, count);
        }
        else if (!SignalActive) pre.Add(data, count, preLimit);
        else if (settings.Mode == "continuous")
        {
            if (tail.Bytes + count >= silenceLimit)
            {
                tail.Clear(); SignalActive = false;
                pre.Add(data, count, preLimit);
            }
            else tail.Add(data, count, silenceLimit);
        }
        else
        {
            Write(data, 0, count);
            silentBytes += count;
            if (silentBytes >= silenceLimit) { CloseFile(); SignalActive = false; silentBytes = 0; }
        }
    }

    private void OpenFile()
    {
        var path = Path.Combine(directory, $"AudioSP_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}.wav.part");
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        try { writer = new WaveFileWriter(stream, format); }
        catch { stream.Dispose(); throw; }
        ActiveFile = path; writtenFrames = 0; fileHealthy = true;
    }

    private void Write(byte[] data, int offset, int count)
    {
        while (count > 0)
        {
            if (writer != null && writtenFrames == maxFrames) CloseFile();
            if (writer == null) OpenFile();
            var bytes = (int)Math.Min(count, (maxFrames - writtenFrames) * format.BlockAlign);
            try { writer!.Write(data, offset, bytes); }
            catch { fileHealthy = false; throw; }
            writtenFrames += bytes / format.BlockAlign;
            offset += bytes; count -= bytes;
        }
    }

    private void CloseFile()
    {
        if (writer == null) return;
        var closing = writer; var partial = ActiveFile!;
        writer = null; ActiveFile = null;
        closing.Dispose(); // A failed finalization leaves .part out of the archive.
        if (!fileHealthy) { AppLogger.Write(AppLogLevel.Error, "Incomplete WAV retained: " + partial); return; }
        if (writtenFrames == 0) { File.Delete(partial); return; }
        var wav = partial[..^5];
        File.Move(partial, wav);
        Saved++;
        AppLogger.Write(AppLogLevel.Information, "Recording finalized: " + wav);
        if (settings.Format == "MP3") Mp3ConversionWorker.Enqueue(wav, settings.Mp3BitrateKbps);
    }

    public void Complete()
    {
        Exception? error = null;
        try { if (!failed && fileHealthy) tail.Flush(Write); }
        catch (Exception ex) { error = ex; }
        try { CloseFile(); }
        catch (Exception ex) { error ??= ex; }
        pre.Clear(); tail.Clear(); SignalActive = false;
        if (error != null) throw new IOException("Could not finalize recording; unfinished files are retained as .part.", error);
    }

    private sealed class PcmBuffer
    {
        private readonly Queue<byte[]> chunks = new();
        private int headOffset;
        public long Bytes { get; private set; }
        public void Add(byte[] data, int count, long limit)
        {
            if (limit <= 0) return;
            var keep = (int)Math.Min(count, limit);
            chunks.Enqueue(data.AsSpan(count - keep, keep).ToArray()); Bytes += keep;
            while (Bytes > limit)
            {
                var remove = (int)Math.Min(Bytes - limit, chunks.Peek().Length - headOffset);
                headOffset += remove; Bytes -= remove;
                if (headOffset == chunks.Peek().Length) { chunks.Dequeue(); headOffset = 0; }
            }
        }
        public void Flush(Action<byte[], int, int> write)
        {
            while (chunks.Count > 0)
            {
                var chunk = chunks.Peek(); var count = chunk.Length - headOffset;
                write(chunk, headOffset, count);
                chunks.Dequeue(); Bytes -= count; headOffset = 0;
            }
        }
        public void Clear() { chunks.Clear(); Bytes = 0; headOffset = 0; }
    }
}

internal sealed record CaptureState(bool Active, bool Busy, bool Signal, bool Writing, bool IntervalStarted,
    double Db, string? File, long Saved, string? Error);

internal sealed class CaptureController
{
    private readonly object gate = new();
    private WasapiCapture? capture;
    private MMDevice? device;
    private RecordingFiles? files;
    private EventHandler<WaveInEventArgs>? dataHandler;
    private EventHandler<StoppedEventArgs>? stoppedHandler;
    private long generation;
    private bool active;
    private bool stopping;
    private double db = -100;
    private long saved;
    private string? error;
    public event Action<long, Exception>? Failed;

    public CaptureState State
    {
        get
        {
            lock (gate) return new(active, capture != null || stopping, files?.SignalActive ?? false,
                files?.HasWriter ?? false, files?.IntervalStarted ?? false, db, files?.ActiveFile, saved + (files?.Saved ?? 0), error);
        }
    }

    public void Start(RecorderSettings settings, string profilePath)
    {
        long startedGeneration = 0;
        try
        {
            lock (gate)
            {
                if (capture != null || stopping) return;
                var snapshot = settings.Snapshot();
                startedGeneration = ++generation;
                activeThreshold = snapshot.ThresholdDb;
                error = null; db = -100;
                using var enumerator = new MMDeviceEnumerator();
                device = string.IsNullOrWhiteSpace(snapshot.DeviceId)
                    ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications)
                    : enumerator.GetDevice(snapshot.DeviceId);
                capture = new WasapiCapture(device, false, 100);
                files = new RecordingFiles(snapshot, profilePath, capture.WaveFormat);
                var source = capture;
                dataHandler = (sender, args) => OnData(source, startedGeneration, args);
                stoppedHandler = (sender, args) => OnStopped(source, startedGeneration, args);
                capture.DataAvailable += dataHandler; capture.RecordingStopped += stoppedHandler;
                active = true;
                capture.StartRecording();
                AppLogger.Write(AppLogLevel.Information, "Capture started: " + device.FriendlyName);
            }
        }
        catch (Exception ex)
        {
            lock (gate) error = "Audio capture failed: " + ex.Message;
            Stop(startedGeneration);
            throw;
        }
    }

    private void OnData(WasapiCapture source, long expectedGeneration, WaveInEventArgs args)
    {
        Exception? failure = null;
        lock (gate)
        {
            if (!active || stopping || generation != expectedGeneration || !ReferenceEquals(capture, source) || args.BytesRecorded == 0) return;
            try
            {
                if (!RecorderForm.TryGetRms(args.Buffer, args.BytesRecorded, source.WaveFormat, out var rms))
                    throw new InvalidDataException("Unsupported capture sample format: " + source.WaveFormat);
                db = 20 * Math.Log10(Math.Max(1e-7, rms));
                files!.Process(args.Buffer, args.BytesRecorded, db >= activeThreshold);
            }
            catch (Exception ex) { active = false; error = "Audio recording failed: " + ex.Message; failure = ex; }
        }
        if (failure != null) NotifyFailure(expectedGeneration, failure);
    }

    private double activeThreshold;
    private void OnStopped(WasapiCapture source, long expectedGeneration, StoppedEventArgs args)
    {
        Exception failure;
        lock (gate)
        {
            if (!active || stopping || generation != expectedGeneration || !ReferenceEquals(capture, source)) return;
            failure = args.Exception ?? new IOException("The capture device stopped unexpectedly.");
            active = false; error = "Audio capture stopped: " + failure.Message;
        }
        NotifyFailure(expectedGeneration, failure);
    }

    private void NotifyFailure(long expectedGeneration, Exception failure)
    {
        AppLogger.Write(AppLogLevel.Error, "Audio capture failed", failure);
        // Subscribers schedule Stop on the UI/service context, never on the audio callback.
        Failed?.Invoke(expectedGeneration, failure);
    }

    public bool Stop(long? expectedGeneration = null)
    {
        WasapiCapture? oldCapture;
        MMDevice? oldDevice;
        lock (gate)
        {
            if ((expectedGeneration.HasValue && expectedGeneration.Value != generation) || stopping) return false;
            if (capture == null && device == null && files == null) return false;
            stopping = true; active = false;
            oldCapture = capture; oldDevice = device;
            capture = null; device = null;
            if (oldCapture != null)
            {
                oldCapture.DataAvailable -= dataHandler; oldCapture.RecordingStopped -= stoppedHandler;
            }
            dataHandler = null; stoppedHandler = null;
        }
        // StopRecording can wait for the audio thread. Never hold gate during stop/dispose.
        Exception? failure = null;
        try { oldCapture?.StopRecording(); }
        catch (Exception ex) { failure = ex; }
        try { oldCapture?.Dispose(); }
        catch (Exception ex) { failure ??= ex; }
        try { oldDevice?.Dispose(); }
        catch (Exception ex) { failure ??= ex; }
        lock (gate)
        {
            try { files?.Complete(); }
            catch (Exception ex) { failure ??= ex; }
            finally
            {
                saved += files?.Saved ?? 0; files = null; stopping = false;
                if (failure != null) error = (error == null ? "" : error + "\n") + "Stopping/finalizing failed: " + failure.Message;
            }
        }
        if (failure != null) AppLogger.Write(AppLogLevel.Error, "Capture shutdown failed", failure);
        return true;
    }
}

internal sealed class DeviceChoice(string id, string name)
{
    public string Id { get; } = id;
    public override string ToString() => name;
}

internal sealed class RecorderForm : Form
{
    private readonly string configPath;
    private RecorderSettings settings;
    private readonly ComboBox devices = new();
    private readonly ComboBox mode = new();
    private readonly ComboBox format = new();
    private readonly ComboBox mp3Bitrate = new();
    private readonly NumericUpDown customBitrate = new() { Minimum = 32, Maximum = 320, Value = 128, Width = 90 };
    private readonly TextBox folder = new();
    private readonly TrackBar threshold = new() { Minimum = -70, Maximum = -5, TickFrequency = 5 };
    private readonly NumericUpDown silence = new() { Minimum = 1, Maximum = 60, DecimalPlaces = 1, Increment = 0.5M };
    private readonly NumericUpDown preroll = new() { Minimum = 0, Maximum = 5000, Increment = 100 };
    private readonly NumericUpDown maxMinutes = new() { Minimum = 0, Maximum = 1440, DecimalPlaces = 1, Increment = 0.5M, Value = 4 };
    private readonly Label thresholdText = new();
    private readonly Label status = new();
    private readonly Label level = new();
    private readonly Label currentFile = new();
    private readonly Label savedCount = new();
    private readonly ProgressBar meter = new() { Minimum = 0, Maximum = 100 };
    private readonly SignalGraph graph = new() { Dock = DockStyle.Fill, MinimumSize = new Size(200, 92), Margin = new Padding(2, 8, 2, 4) };
    private readonly TabControl tabs = new() { Dock = DockStyle.Fill };
    private readonly ListView archiveList = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false };
    private readonly PlaybackGraph playbackGraph = new() { Dock = DockStyle.Fill, MinimumSize = new Size(300, 130) };
    private readonly TrackBar seekBar = new() { Dock = DockStyle.Fill, Minimum = 0, Maximum = 1000, TickStyle = TickStyle.None };
    private readonly TrackBar volumeBar = new() { Width = 120, Minimum = 0, Maximum = 100, Value = 80, TickStyle = TickStyle.None };
    private readonly Label playbackPosition = new() { AutoSize = true, Text = "00:00 / 00:00" };
    private readonly Label playbackFile = new() { AutoEllipsis = true, Dock = DockStyle.Fill, Text = "Выберите запись" };
    private readonly Button playPauseButton = new() { Text = "▶", Width = 48 };
    private readonly System.Windows.Forms.Timer archiveTimer = new() { Interval = 250 };
    private AudioFileReader? audioReader;
    private WaveOutEvent? audioOutput;
    private string? playingPath;
    private bool isSeeking;
    private readonly Button startButton = new() { Text = "Начать запись" };
    private readonly Button stopButton = new() { Text = "Остановить", Enabled = false };
    private readonly System.Windows.Forms.Timer uiTimer = new() { Interval = 200 };
    private readonly NotifyIcon tray = new() { Text = "AudioSP — аудиорегистратор" };
    private Icon? trayIcon;
    private readonly CheckBox startMinimized = new() { Text = "Запускать свёрнутой в трей", AutoSize = true };
    private readonly CheckBox minimizeOnClose = new() { Text = "Сворачивать при закрытии окна", AutoSize = true, Checked = true };
    private readonly CheckBox loggingEnabled = new() { Text = "Вести журнал работы", AutoSize = true };
    private readonly TextBox logPath = new();
    private readonly CheckedListBox logLevels = new() { CheckOnClick = true, Height = 112, Width = 235 };
    private bool allowClose;
    private readonly CaptureController recorder = new();
    private string? persistentError;
    private bool closing;
    private CancellationTokenSource? waveformCancellation;
    private int playbackGeneration;
    private readonly SemaphoreSlim waveformGate = new(1, 1);

    public RecorderForm(string configPath)
    {
        this.configPath = configPath;
        Text = "AudioSP — аудиорегистратор";
        MinimumSize = new Size(820, 600);
        Size = new Size(1000, 720);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9.5f);
        BackColor = Color.FromArgb(241, 244, 248);
        settings = LoadSettings();
        AppLogger.Configure(settings, configPath);
        InitializeTrayIcon();
        AppLogger.Write(AppLogLevel.Information, "GUI started; profile=" + configPath);
        BuildUi();
        LoadDevices();
        ApplySettings();
        recorder.Failed += (generation, error) => PostUi(() =>
        {
            if (!recorder.Stop(generation)) return;
            persistentError = recorder.State.Error ?? error.Message;
            if (startButton.IsHandleCreated) { startButton.Enabled = true; stopButton.Enabled = false; }
            UpdateDisplay();
        });
        Mp3ConversionWorker.Failed += OnConversionFailed;
        uiTimer.Tick += (_, _) => UpdateDisplay();
        uiTimer.Start();
        Shown += (_, _) =>
        {
            if (settings.StartMinimized)
                BeginInvoke(new Action(() => { AppLogger.Write(AppLogLevel.Debug, "Applying start-minimized setting"); WindowState = FormWindowState.Minimized; ShowInTaskbar = false; Hide(); }));
        };
        var trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("Начать запись", null, (_, _) => StartCapture());
        trayMenu.Items.Add("Остановить запись", null, (_, _) => StopCapture());
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("Показать", null, (_, _) => RestoreFromTray());
        trayMenu.Items.Add("Открыть папку записей", null, (_, _) => OpenFolder());
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("Выход", null, (_, _) => { AppLogger.Write(AppLogLevel.Information, "Exit requested from tray"); allowClose = true; Close(); });
        tray.ContextMenuStrip = trayMenu;
        tray.DoubleClick += (_, _) => RestoreFromTray();
        tray.Visible = true;
        AppLogger.Write(AppLogLevel.Information, "Tray icon registered and visible");
        FormClosing += (_, e) =>
        {
            if (!allowClose && settings.MinimizeOnClose && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; AppLogger.Write(AppLogLevel.Information, "Window hidden to tray by close action"); ShowInTaskbar = false; Hide(); tray.ShowBalloonTip(1200, "AudioSP", "Программа продолжает работу в системном трее.", ToolTipIcon.Info); return; }
            closing = true;
            uiTimer.Stop(); archiveTimer.Stop();
            StopCapture(); StopPlayback();
            Mp3ConversionWorker.Failed -= OnConversionFailed;
            uiTimer.Dispose(); archiveTimer.Dispose();
            tray.Visible = false; tray.Dispose(); trayIcon?.Dispose(); trayIcon = null;
        };
    }

    private void PostUi(Action action)
    {
        if (closing || IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(new Action(() => { if (!closing && !IsDisposed) action(); })); }
        catch (InvalidOperationException) { /* The window is already closing. */ }
    }
    private void OnConversionFailed(string message) => PostUi(() => { persistentError = message; UpdateDisplay(); });

    private void InitializeTrayIcon()
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("AudioSPAnalog.Gui.audiosp-icon.ico")
                ?? throw new FileNotFoundException("Embedded tray icon resource is missing.");
            trayIcon = new Icon(stream);
        }
        catch (Exception ex)
        {
            trayIcon = (Icon)SystemIcons.Application.Clone();
            AppLogger.Write(AppLogLevel.Warning, "Could not load custom tray icon; using Windows default icon", ex);
        }
        Icon = trayIcon;
        tray.Icon = trayIcon;
    }

    private void BuildUi()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18), ColumnCount = 1, RowCount = 3 };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 62));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 70));
        Controls.Add(root);

        var header = new Panel { Dock = DockStyle.Fill };
        header.Controls.Add(new Label { Text = "AudioSP", Font = new Font("Segoe UI", 22, FontStyle.Bold), ForeColor = Color.FromArgb(30, 63, 90), AutoSize = true, Location = new Point(0, 2) });
        header.Controls.Add(new Label { Text = "Аудиорегистратор · локальная запись", ForeColor = Color.DimGray, AutoSize = true, Location = new Point(132, 19) });
        var configButton = new Button { Text = "Сохранить настройки", AutoSize = true, Anchor = AnchorStyles.Top | AnchorStyles.Right, Location = new Point(Width - 230, 12) };
        configButton.Click += (_, _) => SaveSettingsFromUi();
        header.Controls.Add(configButton);
        var helpButton = new Button { Text = "О программе / Справка", AutoSize = true, Anchor = AnchorStyles.Top | AnchorStyles.Right, Location = new Point(Width - 430, 12) };
        helpButton.Click += (_, _) => ShowAbout(); header.Controls.Add(helpButton);
        root.Controls.Add(header, 0, 0);

        var recordPage = new TabPage("Запись");
        var archivePage = new TabPage("Архив записей");
        tabs.TabPages.Add(recordPage); tabs.TabPages.Add(archivePage);
        tabs.SelectedIndexChanged += (_, _) => { if (tabs.SelectedTab == archivePage) RefreshArchive(); };
        BuildArchivePage(archivePage);
        var recordingLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        recordingLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 220)); recordingLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        recordPage.Controls.Add(recordingLayout);

        var monitor = Card();
        var monitorLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, Padding = new Padding(14, 8, 14, 8) };
        monitorLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 65)); monitorLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
        monitorLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28)); monitorLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28)); monitorLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        status.Text = "Остановлено"; status.Font = new Font(Font, FontStyle.Bold); status.ForeColor = Color.FromArgb(34, 101, 78); status.Dock = DockStyle.Fill; status.TextAlign = ContentAlignment.MiddleLeft;
        level.Text = "Уровень: −∞ dB"; level.Dock = DockStyle.Fill; level.TextAlign = ContentAlignment.MiddleRight;
        meter.Dock = DockStyle.Fill; meter.Style = ProgressBarStyle.Continuous;
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false };
        startButton.Height = 34; stopButton.Height = 34; startButton.Click += (_, _) => StartCapture(); stopButton.Click += (_, _) => StopCapture();
        actions.Controls.Add(stopButton); actions.Controls.Add(startButton);
        monitorLayout.Controls.Add(status, 0, 0); monitorLayout.Controls.Add(level, 1, 0); monitorLayout.Controls.Add(meter, 0, 1); monitorLayout.Controls.Add(actions, 1, 1);
        monitorLayout.Controls.Add(graph, 0, 2); monitorLayout.SetColumnSpan(graph, 2);
        monitor.Controls.Add(monitorLayout); recordingLayout.Controls.Add(monitor, 0, 0);

        var columns = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = new Padding(0, 14, 0, 8) };
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50)); columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        var sourceCard = Card(); var recordCard = Card();
        var source = NewFields("Источник и канал");
        devices.DropDownStyle = ComboBoxStyle.DropDownList; devices.Width = 430;
        var refresh = new Button { Text = "Обновить устройства", AutoSize = true }; refresh.Click += (_, _) => LoadDevices();
        AddField(source, "Устройство захвата", Row(devices, refresh));
        folder.Width = 320; var browse = new Button { Text = "Обзор…", AutoSize = true }; browse.Click += (_, _) => BrowseFolder();
        AddField(source, "Папка архива", Row(folder, browse));
        threshold.Width = 300; threshold.ValueChanged += (_, _) => thresholdText.Text = $"{threshold.Value} dB";
        thresholdText.AutoSize = true; thresholdText.Text = "−38 dB";
        AddField(source, "Порог акустопуска", Row(threshold, thresholdText));
        silence.Width = 120; AddField(source, "Задержка закрытия после тишины (сек.)", silence);
        preroll.Width = 120; AddField(source, "Предварительная запись (мс)", preroll);
        sourceCard.Controls.Add(source);

        var rec = NewFields("Запись и хранение");
        mode.DropDownStyle = ComboBoxStyle.DropDownList; mode.Items.AddRange([
            new Choice("continuous", "Один общий файл"),
            new Choice("intervals", "Файлы равными интервалами"),
            new Choice("clips", "Отдельный файл на каждый сигнал")
        ]);
        AddField(rec, "Режим", mode);
        format.DropDownStyle = ComboBoxStyle.DropDownList; format.Items.AddRange(["WAV", "MP3 (FFmpeg встроен)"]); AddField(rec, "Формат", format);
        mp3Bitrate.DropDownStyle = ComboBoxStyle.DropDownList; mp3Bitrate.Items.AddRange(["64 кбит/с", "96 кбит/с", "128 кбит/с", "160 кбит/с", "192 кбит/с", "256 кбит/с", "320 кбит/с", "Свой…"]);
        mp3Bitrate.SelectedIndexChanged += (_, _) => customBitrate.Enabled = mp3Bitrate.SelectedIndex == 7;
        AddField(rec, "Битрейт MP3", Row(mp3Bitrate, customBitrate));
        maxMinutes.Width = 120; AddField(rec, "Максимальная длительность файла (минуты; 0 — без ограничения)", maxMinutes);
        startMinimized.Checked = settings.StartMinimized; AddField(rec, "Запуск программы", startMinimized);
        minimizeOnClose.Checked = settings.MinimizeOnClose; AddField(rec, "Закрытие окна", minimizeOnClose);
        loggingEnabled.Checked = settings.LoggingEnabled; AddField(rec, "Диагностика", loggingEnabled);
        logPath.Width = 205; logPath.Text = settings.LogFilePath;
        var browseLog = new Button { Text = "…", Width = 32 }; browseLog.Click += (_, _) => BrowseLogPath();
        AddField(rec, "Файл журнала (по умолчанию рядом с программой)", Row(logPath, browseLog));
        logLevels.Items.Clear();
        foreach (var logLevel in Enum.GetNames<AppLogLevel>()) logLevels.Items.Add(logLevel, settings.LogLevels.Contains(logLevel, StringComparer.OrdinalIgnoreCase));
        var allLevels = new Button { Text = "Все", AutoSize = true }; allLevels.Click += (_, _) => SetAllLogLevels(true);
        var noLevels = new Button { Text = "Отменить всё", AutoSize = true }; noLevels.Click += (_, _) => SetAllLogLevels(false);
        AddField(rec, "Уровни журнала", Row(logLevels, new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, Controls = { allLevels, noLevels } }));
        currentFile.Text = "Текущий файл: —"; currentFile.AutoEllipsis = true; currentFile.Dock = DockStyle.Fill; currentFile.Margin = new Padding(3, 12, 3, 3);
        savedCount.Text = "Файлов в этой сессии: 0"; savedCount.AutoSize = true;
        var openFolder = new Button { Text = "Открыть папку архива", AutoSize = true }; openFolder.Click += (_, _) => OpenFolder();
        AddField(rec, "Сеанс", Row(savedCount, openFolder));
        rec.Controls.Add(currentFile);
        recordCard.Controls.Add(rec);
        columns.Controls.Add(sourceCard, 0, 0); columns.Controls.Add(recordCard, 1, 0); recordingLayout.Controls.Add(columns, 0, 1);

        var footer = new Panel { Dock = DockStyle.Fill, Padding = new Padding(2, 8, 2, 2) };
        footer.Controls.Add(new Label { Text = "AudioSP GUI · настройки и записи сохраняются рядом с программой", ForeColor = Color.DimGray, AutoSize = true, Location = new Point(4, 18) });
        root.Controls.Add(tabs, 0, 1);
        root.Controls.Add(footer, 0, 2);
    }

    private static Panel Card() => new() { Dock = DockStyle.Fill, BackColor = Color.White, Padding = new Padding(12), Margin = new Padding(5) };
    private static FlowLayoutPanel NewFields(string title)
    {
        var p = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(10) };
        p.Controls.Add(new Label { Text = title, Font = new Font("Segoe UI", 12, FontStyle.Bold), ForeColor = Color.FromArgb(30, 63, 90), AutoSize = true, Margin = new Padding(3, 4, 3, 10) });
        return p;
    }
    private static Control Row(params Control[] controls)
    {
        var f = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0), Padding = new Padding(0) };
        foreach (var c in controls) { c.Margin = new Padding(0, 2, 7, 2); f.Controls.Add(c); }
        return f;
    }
    private static void AddField(FlowLayoutPanel target, string label, Control control)
    {
        var box = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(3, 3, 3, 8) };
        box.Controls.Add(new Label { Text = label, AutoSize = true, ForeColor = Color.FromArgb(72, 82, 94), Margin = new Padding(0, 0, 0, 4) }); box.Controls.Add(control); target.Controls.Add(box);
    }
    private void BuildArchivePage(TabPage page)
    {
        archiveList.Columns.Add("Файл", 390); archiveList.Columns.Add("Дата записи", 145); archiveList.Columns.Add("Размер", 100);
        archiveList.DoubleClick += (_, _) => PlaySelected();
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Padding = new Padding(8) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42)); layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42)); layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Padding = new Padding(2) };
        var refresh = new Button { Text = "Обновить", AutoSize = true };
        refresh.Click += (_, _) => RefreshArchive();
        var openFolder = new Button { Text = "Открыть папку", AutoSize = true };
        openFolder.Click += (_, _) => OpenFolder();
        var folderPath = new Label { AutoSize = true, Padding = new Padding(8, 7, 0, 0), ForeColor = Color.DimGray, Text = "Папка записей: " + OutputDirectory };
        toolbar.Controls.Add(refresh); toolbar.Controls.Add(openFolder); toolbar.Controls.Add(folderPath);
        layout.Controls.Add(toolbar, 0, 0); layout.SetColumnSpan(toolbar, 2);

        var listPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(4), BackColor = Color.White };
        archiveList.BorderStyle = BorderStyle.None; listPanel.Controls.Add(archiveList);
        layout.Controls.Add(listPanel, 0, 1);

        var playerPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(12), BackColor = Color.White };
        playerPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 30)); playerPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        playerPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 34)); playerPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        playbackFile.Font = new Font("Segoe UI", 10, FontStyle.Bold); playbackFile.TextAlign = ContentAlignment.MiddleLeft;
        playerPanel.Controls.Add(playbackFile, 0, 0); playerPanel.Controls.Add(playbackGraph, 0, 1);
        var seekPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        seekPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); seekPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 104));
        seekPanel.Controls.Add(seekBar, 0, 0); seekPanel.Controls.Add(playbackPosition, 1, 0);
        playerPanel.Controls.Add(seekPanel, 0, 2);

        var controls = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, FlowDirection = FlowDirection.LeftToRight, Padding = new Padding(0, 5, 0, 0) };
        var previous = new Button { Text = "|◀", Width = 42, Height = 32 };
        var stop = new Button { Text = "■", Width = 42, Height = 32 };
        var next = new Button { Text = "▶|", Width = 42, Height = 32 };
        playPauseButton.Height = 32;
        previous.Click += (_, _) => PlayRelative(-1); next.Click += (_, _) => PlayRelative(1); stop.Click += (_, _) => StopPlayback(); playPauseButton.Click += (_, _) => TogglePlayback();
        controls.Controls.Add(previous); controls.Controls.Add(playPauseButton); controls.Controls.Add(stop); controls.Controls.Add(next);
        controls.Controls.Add(new Label { Text = "Громкость", AutoSize = true, Padding = new Padding(12, 7, 0, 0) });
        volumeBar.Height = 30; volumeBar.ValueChanged += (_, _) => { if (audioReader != null) audioReader.Volume = volumeBar.Value / 100f; };
        controls.Controls.Add(volumeBar); playerPanel.Controls.Add(controls, 0, 3);
        layout.Controls.Add(playerPanel, 1, 1);
        page.Controls.Add(layout);

        seekBar.MouseDown += (_, _) => isSeeking = true;
        seekBar.MouseUp += (_, _) => { SeekPlayback(); isSeeking = false; };
        seekBar.KeyUp += (_, _) => SeekPlayback();
        playbackGraph.SeekRequested += seconds => SeekPlayback(seconds);
        archiveTimer.Tick += (_, _) => UpdatePlaybackUi(); archiveTimer.Start();
    }
    private string ArchiveDirectory
    {
        get
        {
            var path = string.IsNullOrWhiteSpace(folder.Text) ? "recordings" : folder.Text.Trim();
            return RecorderSettings.ResolveOutput(configPath, path);
        }
    }
    private void RefreshArchive()
    {
        try
        {
            Directory.CreateDirectory(ArchiveDirectory);
            var selected = archiveList.SelectedItems.Count > 0 ? archiveList.SelectedItems[0].Tag as string : playingPath;
            // Keep only 200 metadata entries in memory, even for very large archives.
            var newest = new PriorityQueue<FileInfo, DateTime>();
            foreach (var path in Directory.EnumerateFiles(ArchiveDirectory))
            {
                var extension = Path.GetExtension(path);
                if (!extension.Equals(".wav", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists || info.Length == 0) continue;
                    newest.Enqueue(info, info.LastWriteTimeUtc);
                    if (newest.Count > 200) newest.Dequeue();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { AppLogger.Write(AppLogLevel.Warning, "Skipping unavailable archive entry: " + path, ex); }
            }
            archiveList.BeginUpdate();
            try
            {
                archiveList.Items.Clear();
                foreach (var info in newest.UnorderedItems.Select(x => x.Element).OrderByDescending(x => x.LastWriteTimeUtc))
                {
                    var item = new ListViewItem(info.Name) { Tag = info.FullName };
                    item.SubItems.Add(info.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"));
                    item.SubItems.Add(FormatBytes(info.Length)); archiveList.Items.Add(item);
                    if (string.Equals(info.FullName, selected, StringComparison.OrdinalIgnoreCase)) item.Selected = true;
                }
            }
            finally { archiveList.EndUpdate(); }
        }
        catch (Exception ex) { AppLogger.Write(AppLogLevel.Error, "Archive list refresh failed", ex); MessageBox.Show(this, ex.Message, "Ошибка архива", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }
    private static string FormatBytes(long bytes) => bytes < 1024 * 1024 ? $"{bytes / 1024d:0} KB" : $"{bytes / 1024d / 1024d:0.0} MB";
    private void PlaySelected()
    {
        if (archiveList.SelectedItems.Count == 0 || archiveList.SelectedItems[0].Tag is not string path) return;
        try
        {
            StopPlayback();
            audioReader = new AudioFileReader(path) { Volume = volumeBar.Value / 100f };
            audioOutput = new WaveOutEvent(); audioOutput.Init(audioReader); audioOutput.Play(); playingPath = path;
            playbackFile.Text = Path.GetFileName(path); playPauseButton.Text = "Ⅱ";
            var duration = audioReader.TotalTime.TotalSeconds;
            playbackGraph.SetWaveform([], duration); playbackGraph.SetPosition(0);
            waveformCancellation = new CancellationTokenSource();
            _ = LoadWaveformAsync(path, duration, playbackGeneration, waveformCancellation.Token);
            AppLogger.Write(AppLogLevel.Information, "Archive playback started: " + path);
        }
        catch (Exception ex) { AppLogger.Write(AppLogLevel.Error, "Archive playback failed: " + path, ex); MessageBox.Show(this, ex.Message, "Не удалось воспроизвести запись", MessageBoxButtons.OK, MessageBoxIcon.Error); StopPlayback(); }
    }
    private async Task LoadWaveformAsync(string path, double duration, int generation, CancellationToken token)
    {
        try
        {
            var points = await Task.Run(async () =>
            {
                await waveformGate.WaitAsync(token).ConfigureAwait(false);
                try { return ReadWaveform(path, token); }
                finally { waveformGate.Release(); }
            }, token);
            if (token.IsCancellationRequested || closing || IsDisposed || generation != playbackGeneration || playingPath != path) return;
            playbackGraph.SetWaveform(points, duration);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || closing || IsDisposed || generation != playbackGeneration) return;
            AppLogger.Write(AppLogLevel.Warning, "Waveform decoding failed: " + path, ex);
            playbackFile.Text = Path.GetFileName(path) + " — график недоступен: " + ex.Message;
        }
    }
    private static float[] ReadWaveform(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var reader = new AudioFileReader(path);
        const int pointLimit = 2000;
        var samplesPerPoint = Math.Max(1L, (long)Math.Ceiling(reader.Length / (double)sizeof(float) / pointLimit));
        var sums = new double[pointLimit]; var counts = new long[pointLimit];
        var samples = new float[8192]; long sampleIndex = 0; var used = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var read = reader.Read(samples, 0, samples.Length);
            if (read == 0) break;
            for (var i = 0; i < read; i++, sampleIndex++)
            {
                var point = (int)Math.Min(pointLimit - 1, sampleIndex / samplesPerPoint);
                var value = float.IsFinite(samples[i]) ? samples[i] : 0;
                sums[point] += (double)value * value; counts[point]++;
                used = Math.Max(used, point + 1);
            }
        }
        var result = new float[Math.Max(1, used)];
        for (var i = 0; i < used; i++) result[i] = (float)Math.Sqrt(sums[i] / Math.Max(1, counts[i]));
        return result;
    }
    private void TogglePlayback()
    {
        if (audioReader == null || audioOutput == null) { PlaySelected(); return; }
        if (audioOutput.PlaybackState == PlaybackState.Playing) { audioOutput.Pause(); playPauseButton.Text = "▶"; }
        else { if (audioReader.Position >= audioReader.Length) audioReader.Position = 0; audioOutput.Play(); playPauseButton.Text = "Ⅱ"; }
    }
    private void StopPlayback()
    {
        playbackGeneration++;
        waveformCancellation?.Cancel(); waveformCancellation?.Dispose(); waveformCancellation = null;
        var output = audioOutput; var reader = audioReader;
        audioOutput = null; audioReader = null; playingPath = null;
        try { output?.Stop(); }
        catch (Exception ex) { AppLogger.Write(AppLogLevel.Warning, "Playback stop failed", ex); }
        try { output?.Dispose(); }
        catch (Exception ex) { AppLogger.Write(AppLogLevel.Warning, "Playback output disposal failed", ex); }
        try { reader?.Dispose(); }
        catch (Exception ex) { AppLogger.Write(AppLogLevel.Warning, "Playback reader disposal failed", ex); }
        if (playPauseButton.IsHandleCreated) playPauseButton.Text = "▶";
        playbackGraph.SetWaveform([], 0); playbackGraph.SetPosition(0);
        playbackPosition.Text = "00:00 / 00:00"; seekBar.Value = 0;
    }
    private void PlayRelative(int delta)
    {
        var index = archiveList.SelectedIndices.Count > 0 ? archiveList.SelectedIndices[0] : -1;
        index = Math.Clamp(index + delta, 0, Math.Max(0, archiveList.Items.Count - 1));
        if (archiveList.Items.Count == 0) return;
        foreach (ListViewItem item in archiveList.SelectedItems) item.Selected = false;
        archiveList.Items[index].Selected = true; archiveList.Items[index].Focused = true;
        archiveList.EnsureVisible(index); PlaySelected();
    }
    private void SeekPlayback() { if (audioReader != null) SeekPlayback(audioReader.TotalTime.TotalSeconds * seekBar.Value / seekBar.Maximum); }
    private void SeekPlayback(double seconds)
    {
        if (audioReader == null) return;
        audioReader.CurrentTime = TimeSpan.FromSeconds(Math.Clamp(seconds, 0, audioReader.TotalTime.TotalSeconds)); playbackGraph.SetPosition(audioReader.CurrentTime.TotalSeconds);
        if (audioOutput?.PlaybackState == PlaybackState.Stopped) audioOutput.Play();
    }
    private void UpdatePlaybackUi()
    {
        if (audioReader == null) return;
        var duration = audioReader.TotalTime.TotalSeconds; var position = audioReader.CurrentTime.TotalSeconds;
        if (!isSeeking) seekBar.Value = duration <= 0 ? 0 : Math.Clamp((int)(position / duration * seekBar.Maximum), seekBar.Minimum, seekBar.Maximum);
        playbackPosition.Text = $"{FormatTime(position)} / {FormatTime(duration)}"; playbackGraph.SetPosition(position);
        if (audioOutput?.PlaybackState == PlaybackState.Stopped && position >= duration - 0.1) { audioReader.Position = 0; playPauseButton.Text = "▶"; }
    }
    private static string FormatTime(double seconds) { var t = TimeSpan.FromSeconds(Math.Max(0, seconds)); return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss"); }
    private void LoadDevices()
    {
        try
        {
            var selected = settings.DeviceId; devices.Items.Clear();
            using var enumerator = new MMDeviceEnumerator();
            foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)) devices.Items.Add(new DeviceChoice(d.ID, d.FriendlyName));
            for (var i = 0; i < devices.Items.Count; i++) if (((DeviceChoice)devices.Items[i]!).Id == selected) devices.SelectedIndex = i;
            if (devices.SelectedIndex < 0 && devices.Items.Count > 0) devices.SelectedIndex = 0;
            if (devices.Items.Count == 0) status.Text = "Аудиоустройства захвата не найдены";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Не удалось получить устройства", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }
    private void ApplySettings()
    {
        folder.Text = settings.OutputFolder; threshold.Value = Math.Clamp((int)settings.ThresholdDb, threshold.Minimum, threshold.Maximum); thresholdText.Text = $"{threshold.Value} dB";
        silence.Value = Math.Clamp((decimal)settings.SilenceSeconds, silence.Minimum, silence.Maximum); preroll.Value = Math.Clamp(settings.PreRollMs, (int)preroll.Minimum, (int)preroll.Maximum);
        maxMinutes.Value = Math.Clamp((decimal)settings.MaxFileMinutes, maxMinutes.Minimum, maxMinutes.Maximum); startMinimized.Checked = settings.StartMinimized; minimizeOnClose.Checked = settings.MinimizeOnClose;
        loggingEnabled.Checked = settings.LoggingEnabled; logPath.Text = settings.LogFilePath;
        for (var i = 0; i < logLevels.Items.Count; i++) logLevels.SetItemChecked(i, settings.LogLevels.Contains(logLevels.Items[i]?.ToString() ?? "", StringComparer.OrdinalIgnoreCase));
        mode.SelectedIndex = settings.Mode switch { "continuous" => 0, "intervals" => 1, _ => 2 }; format.SelectedIndex = settings.Format == "MP3" ? 1 : 0;
        mp3Bitrate.SelectedIndex = settings.Mp3BitrateKbps switch { 64 => 0, 96 => 1, 128 => 2, 160 => 3, 192 => 4, 256 => 5, 320 => 6, _ => 7 };
        customBitrate.Value = Math.Clamp(settings.Mp3BitrateKbps, (int)customBitrate.Minimum, (int)customBitrate.Maximum);
    }
    private RecorderSettings ReadSettings() => new()
    {
        DeviceId = (devices.SelectedItem as DeviceChoice)?.Id ?? "", OutputFolder = string.IsNullOrWhiteSpace(folder.Text) ? "recordings" : folder.Text.Trim(),
        Format = format.SelectedIndex == 1 ? "MP3" : "WAV", Mode = mode.SelectedItem is Choice c ? c.Value : "clips",
        ThresholdDb = threshold.Value, SilenceSeconds = (double)silence.Value, PreRollMs = (int)preroll.Value, MaxFileMinutes = (double)maxMinutes.Value, Mp3BitrateKbps = mp3Bitrate.SelectedIndex switch { 0 => 64, 1 => 96, 3 => 160, 4 => 192, 5 => 256, 6 => 320, 7 => (int)customBitrate.Value, _ => 128 }, StartMinimized = startMinimized.Checked, MinimizeOnClose = minimizeOnClose.Checked,
        LoggingEnabled = loggingEnabled.Checked, LogFilePath = string.IsNullOrWhiteSpace(logPath.Text) ? "AudioSPAnalog.log" : logPath.Text.Trim(),
        LogLevels = logLevels.CheckedItems.Cast<object>().Select(x => x.ToString()!).ToArray()
    };
    private bool SaveSettingsFromUi()
    {
        if (recorder.State.Busy)
        {
            MessageBox.Show(this, "Остановите запись перед сохранением настроек.", "Настройки", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }
        try
        {
            var candidate = ReadSettings();
            candidate.Save(configPath);
            settings = candidate;
            persistentError = null;
            AppLogger.Configure(settings, configPath);
            AppLogger.Write(AppLogLevel.Audit, "Configuration saved: " + configPath);
            status.Text = "Настройки сохранены: " + configPath;
            return true;
        }
        catch (Exception ex)
        {
            persistentError = "Не удалось сохранить настройки: " + ex.Message;
            AppLogger.Write(AppLogLevel.Error, "Failed to save settings", ex);
            UpdateDisplay();
            MessageBox.Show(this, ex.Message, "Не удалось сохранить настройки", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }
    private void RestoreFromTray() { ShowInTaskbar = true; Show(); WindowState = FormWindowState.Normal; Activate(); }
    private RecorderSettings LoadSettings() { try { var loaded = JsonSerializer.Deserialize<RecorderSettings>(File.ReadAllText(configPath)) ?? new(); AppLogger.Write(AppLogLevel.Information, "Profile loaded: " + configPath); return loaded; } catch (FileNotFoundException) { return new(); } catch (Exception ex) { AppLogger.Write(AppLogLevel.Error, "Failed to load profile: " + configPath, ex); return new(); } }
    private void ShowAbout() => MessageBox.Show(this,
        $"AudioSP — аудиорегистратор\nВерсия {Assembly.GetExecutingAssembly().GetName().Version}\n\nЗаписывает AUX/микрофонный вход при превышении порога. Доступны общий файл, файлы равными интервалами и отдельный файл на каждый сигнал. Во вкладке «Архив записей» можно прослушивать и перематывать сохранённые WAV/MP3.\n\nMP3: FFmpeg 9.0.2 essentials (Gyan Doshi), GPL v3, включает libmp3lame. Исходники: github.com/FFmpeg/FFmpeg, commit 946fcce07b. Полный текст лицензии и README сборки встроены в приложение и находятся в папке gui/ffmpeg в исходниках.\n\nСправка: выберите устройство, проверьте живой график, задайте порог ниже уровня речи, формат и папку. Сохраните профиль перед запуском как фонового процесса или службы. Лог по умолчанию выключен; путь при включении — рядом с программой.",
        "О программе и справка", MessageBoxButtons.OK, MessageBoxIcon.Information);
    private void SetAllLogLevels(bool enabled) { for (var i = 0; i < logLevels.Items.Count; i++) logLevels.SetItemChecked(i, enabled); }
    private void BrowseLogPath() { using var d = new SaveFileDialog { Filter = "Журнал AudioSP (*.log)|*.log|Все файлы (*.*)|*.*", FileName = Path.GetFileName(logPath.Text), InitialDirectory = Path.GetDirectoryName(Path.GetFullPath(logPath.Text)) }; if (d.ShowDialog(this) == DialogResult.OK) logPath.Text = d.FileName; }
    private void BrowseFolder() { using var d = new FolderBrowserDialog { SelectedPath = folder.Text }; if (d.ShowDialog(this) == DialogResult.OK) { folder.Text = d.SelectedPath; AppLogger.Write(AppLogLevel.Debug, "Output folder selected: " + d.SelectedPath); } }
    private string OutputDirectory { get { var path = string.IsNullOrWhiteSpace(settings.OutputFolder) ? "recordings" : settings.OutputFolder; return RecorderSettings.ResolveOutput(configPath, path); } }
    private void OpenFolder() { try { Directory.CreateDirectory(OutputDirectory); System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(OutputDirectory) { UseShellExecute = true }); } catch (Exception ex) { MessageBox.Show(this, ex.Message, "Не удалось открыть папку", MessageBoxButtons.OK, MessageBoxIcon.Error); } }

    private void StartCapture()
    {
        if (!SaveSettingsFromUi()) return;
        try
        {
            recorder.Start(settings, configPath);
            startButton.Enabled = false; stopButton.Enabled = true; status.Text = "Слушаю вход · ожидание сигнала";
        }
        catch (Exception ex)
        {
            AppLogger.Write(AppLogLevel.Critical, "Failed to start audio capture", ex);
            StopCapture();
            MessageBox.Show(this, ex.Message, "Не удалось начать запись", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
    internal static bool TryGetRms(byte[] buffer, int bytesRecorded, WaveFormat format, out double rms)
    {
        rms = 0;
        var bits = format.BitsPerSample;
        var bytesPerSample = bits / 8;
        if (bytesPerSample <= 0 || bytesRecorded < bytesPerSample) return false;
        var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat ||
            (format.Encoding == WaveFormatEncoding.Extensible && bits == 32 && format is WaveFormatExtensible ext && ext.SubFormat == new Guid("00000003-0000-0010-8000-00AA00389B71"));
        var isPcm = format.Encoding == WaveFormatEncoding.Pcm || format.Encoding == WaveFormatEncoding.Extensible;
        if (!isFloat && !isPcm) return false;
        var samples = bytesRecorded / bytesPerSample;
        double sum = 0;
        for (var i = 0; i < samples; i++)
        {
            var offset = i * bytesPerSample;
            double sample;
            if (isFloat && bits == 32) sample = BitConverter.ToSingle(buffer, offset);
            else if (isFloat && bits == 64) sample = BitConverter.ToDouble(buffer, offset);
            else if (bits == 16) sample = BitConverter.ToInt16(buffer, offset) / 32768d;
            else if (bits == 24)
            {
                var value = buffer[offset] | buffer[offset + 1] << 8 | buffer[offset + 2] << 16;
                if ((value & 0x800000) != 0) value |= unchecked((int)0xFF000000);
                sample = value / 8388608d;
            }
            else if (bits == 32) sample = BitConverter.ToInt32(buffer, offset) / 2147483648d;
            else return false;
            sum += sample * sample;
        }
        rms = Math.Sqrt(sum / Math.Max(1, samples));
        return true;
    }
    private void StopCapture()
    {
        recorder.Stop();
        if (startButton.IsHandleCreated) { startButton.Enabled = true; stopButton.Enabled = false; status.Text = "Остановлено"; }
    }
    private void UpdateDisplay()
    {
        var state = recorder.State;
        if (state.Active) graph.AddLevel(state.Db);
        level.Text = state.Db <= -99 ? "Уровень: −∞ dB" : $"Уровень: {state.Db:F1} dB";
        graph.SetThreshold(settings.ThresholdDb);
        meter.Value = Math.Clamp((int)((state.Db + 70) / 70 * 100), 0, 100);
        if (state.Active) status.Text = settings.Mode switch
        {
            "intervals" => state.IntervalStarted ? "Запись сигнала · интервальные файлы" : "Интервальные файлы · ожидание сигнала",
            "continuous" => state.Signal ? "Запись сигнала · длинная тишина исключается" : "Общий файл · ожидание сигнала",
            _ => state.Writing ? "Запись сигнала" : "Слушаю вход · ожидание сигнала"
        };
        currentFile.Text = "Текущий файл: " + (state.File ?? "—"); savedCount.Text = $"Файлов в этой сессии: {state.Saved}";
        if (!string.IsNullOrEmpty(persistentError)) status.Text = persistentError;
    }
    private sealed record Choice(string Value, string Name) { public override string ToString() => Name; }
}

internal sealed class SignalGraph : Control
{
    private readonly object gate = new();
    private readonly Queue<(DateTime Time, double Db)> points = new();
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(10);
    private double thresholdDb = -38;
    public void SetThreshold(double value) { thresholdDb = value; Invalidate(); }

    public SignalGraph()
    {
        DoubleBuffered = true;
        BackColor = Color.FromArgb(17, 28, 40);
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
    }

    public void AddLevel(double db)
    {
        lock (gate)
        {
            var now = DateTime.UtcNow;
            points.Enqueue((now, Math.Clamp(db, -90, 0)));
            while (points.Count > 0 && now - points.Peek().Time > Window) points.Dequeue();
        }
        if (IsHandleCreated) BeginInvoke(Invalidate);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var plot = new Rectangle(42, 8, Math.Max(1, ClientSize.Width - 54), Math.Max(1, ClientSize.Height - 28));
        using var gridPen = new Pen(Color.FromArgb(50, 75, 94), 1);
        using var axisBrush = new SolidBrush(Color.FromArgb(166, 183, 197));
        using var axisFont = new Font("Segoe UI", 7.5f);
        foreach (var db in new[] { 0, -20, -40, -60, -80 })
        {
            var y = MapY(db, plot);
            g.DrawLine(gridPen, plot.Left, y, plot.Right, y);
            g.DrawString(db.ToString(), axisFont, axisBrush, 2, y - 7);
        }
        for (var i = 0; i <= 5; i++)
        {
            var x = plot.Left + plot.Width * i / 5;
            g.DrawLine(gridPen, x, plot.Top, x, plot.Bottom);
            if (i < 5) g.DrawString($"-{10 - i * 2}s", axisFont, axisBrush, x + 2, plot.Bottom + 3);
        }
        var thresholdY = MapY(thresholdDb, plot);
        using var thresholdPen = new Pen(Color.FromArgb(255, 183, 77), 1.5f) { DashPattern = [5, 4] };
        g.DrawLine(thresholdPen, plot.Left, thresholdY, plot.Right, thresholdY);

        (DateTime Time, double Db)[] snapshot;
        lock (gate) snapshot = points.ToArray();
        if (snapshot.Length < 2) return;
        var now = DateTime.UtcNow;
        var coords = snapshot.Select(p => new PointF(
            plot.Left + (float)(1 - (now - p.Time).TotalMilliseconds / Window.TotalMilliseconds) * plot.Width,
            MapY(p.Db, plot))).ToArray();
        using var signalPen = new Pen(Color.FromArgb(48, 215, 165), 2.2f);
        g.DrawLines(signalPen, coords);
        using var labelBrush = new SolidBrush(Color.FromArgb(255, 203, 114));
        g.DrawString($"Порог {thresholdDb:0} dB", axisFont, labelBrush, Math.Max(plot.Left, plot.Right - 82), Math.Max(plot.Top, thresholdY - 15));
    }

    private static float MapY(double db, Rectangle plot) => plot.Top + (float)((0 - Math.Clamp(db, -90, 0)) / 90d * plot.Height);
}

internal sealed class PlaybackGraph : Control
{
    private float[] waveform = [];
    private double durationSeconds;
    private double positionSeconds;
    public event Action<double>? SeekRequested;

    public PlaybackGraph()
    {
        DoubleBuffered = true; BackColor = Color.FromArgb(17, 28, 40);
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
        MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left || durationSeconds <= 0) return;
            var left = 12; var right = Math.Max(left + 1, ClientSize.Width - 12);
            SeekRequested?.Invoke(Math.Clamp((e.X - left) / (double)(right - left), 0, 1) * durationSeconds);
        };
    }
    public void SetWaveform(float[] samples, double duration)
    {
        waveform = samples; durationSeconds = duration; Invalidate();
    }
    public void SetPosition(double value) { positionSeconds = value; if (IsHandleCreated) Invalidate(); }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics; g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var plot = new Rectangle(12, 10, Math.Max(1, ClientSize.Width - 24), Math.Max(1, ClientSize.Height - 24));
        using var gridPen = new Pen(Color.FromArgb(44, 69, 88), 1);
        for (var i = 0; i <= 4; i++)
        {
            var y = plot.Top + plot.Height * i / 4;
            g.DrawLine(gridPen, plot.Left, y, plot.Right, y);
        }
        if (waveform.Length == 0 || durationSeconds <= 0)
        {
            using var hint = new SolidBrush(Color.FromArgb(160, 180, 195)); using var font = new Font("Segoe UI", 9);
            g.DrawString("Выберите запись из списка", font, hint, plot.Left + 8, plot.Top + 8); return;
        }
        var mid = plot.Top + plot.Height / 2f; var half = plot.Height * .46f;
        using var wavePen = new Pen(Color.FromArgb(53, 205, 166), Math.Max(1, plot.Width / Math.Max(1, waveform.Length)));
        for (var i = 0; i < waveform.Length; i++)
        {
            var x = plot.Left + (float)i / Math.Max(1, waveform.Length - 1) * plot.Width;
            var amp = Math.Clamp(waveform[i], 0, 1) * half;
            g.DrawLine(wavePen, x, mid - amp, x, mid + amp);
        }
        var cursorX = plot.Left + (float)(Math.Clamp(positionSeconds / durationSeconds, 0, 1) * plot.Width);
        using var cursorPen = new Pen(Color.FromArgb(255, 190, 85), 2);
        g.DrawLine(cursorPen, cursorX, plot.Top, cursorX, plot.Bottom);
    }
}

internal sealed class HeadlessRecorder : IHostedService
{
    private readonly string configPath;
    private readonly CaptureController controller = new();

    public HeadlessRecorder(string configPath) => this.configPath = configPath;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var settings = File.Exists(configPath) ? RecorderSettings.Load(configPath) : new RecorderSettings();
        AppLogger.Configure(settings, configPath);
        AppLogger.Write(AppLogLevel.Information, "Background recorder starting; profile=" + configPath);
        controller.Failed += (_, ex) => AppLogger.Write(AppLogLevel.Critical, "Background audio capture stopped unexpectedly", ex);
        controller.Start(settings, configPath);
        AppLogger.Write(AppLogLevel.Information, "Background recorder started");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        AppLogger.Write(AppLogLevel.Information, "Background recorder stopping");
        controller.Stop();
        return Task.CompletedTask;
    }
}
