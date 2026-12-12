using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AudioSPAnalog;

internal static class AudioCapture
{
    public static string Platform => OperatingSystem.IsWindows() ? "windows-dshow" :
        OperatingSystem.IsLinux() ? "linux-pulse" : OperatingSystem.IsMacOS() ? "macos-avfoundation" : "unsupported";

    public static string ResolveFfmpeg()
    {
        string? configured = Environment.GetEnvironmentVariable("AUDIOSP_FFMPEG");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (!Path.IsPathFullyQualified(configured) || !IsExecutable(configured))
                throw new InvalidOperationException("AUDIOSP_FFMPEG must be an absolute path to an existing executable FFmpeg file.");
            return Path.GetFullPath(configured);
        }
        string name = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        string adjacent = Path.Combine(AppContext.BaseDirectory, name);
        if (IsExecutable(adjacent)) return adjacent;
        if (OperatingSystem.IsWindows())
        {
            // Only use the GUI bundle when an actual development project root is present.
            foreach (string origin in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
            {
                var directory = new DirectoryInfo(origin);
                for (int depth = 0; directory is not null && depth < 8; depth++, directory = directory.Parent)
                {
                    if (!File.Exists(Path.Combine(directory.FullName, "AudioSPAnalog.csproj"))) continue;
                    string bundled = Path.Combine(directory.FullName, "gui", "ffmpeg", "ffmpeg.exe");
                    if (IsExecutable(bundled)) return bundled;
                }
            }
        }
        return FindOnPath(name) ?? throw new FileNotFoundException(
            "FFmpeg was not found. Set AUDIOSP_FFMPEG to its absolute executable path, place it beside the application, or install it on PATH.");
    }

    private static bool IsExecutable(string path)
    {
        if (!File.Exists(path)) return false;
        if (OperatingSystem.IsWindows()) return string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase);
        try
        {
            return (File.GetUnixFileMode(path) &
                (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static string? FindOnPath(string name)
    {
        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            string directory = entry.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(directory)) continue;
            try
            {
                string candidate = Path.GetFullPath(Path.Combine(directory, name));
                if (IsExecutable(candidate)) return candidate;
            }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
            catch (IOException) { }
        }
        return null;
    }

    public static async Task<IReadOnlyList<DeviceInfo>> GetDevicesAsync(CancellationToken ct)
    {
        EnsurePlatform();
        if (OperatingSystem.IsLinux())
        {
            var devices = new List<DeviceInfo> { new("default", "Default PulseAudio source") };
            string? pactl = FindOnPath("pactl");
            if (pactl is null) return devices;
            try
            {
                var result = await RunAsync(pactl, new[] { "--format=json", "list", "sources" }, TimeSpan.FromSeconds(8), ct);
                if (result.ExitCode != 0) return devices;
                using var json = JsonDocument.Parse(result.Stdout);
                foreach (var source in json.RootElement.EnumerateArray())
                {
                    if (!source.TryGetProperty("name", out var nameValue)) continue;
                    string? name = nameValue.GetString();
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    string description = source.TryGetProperty("description", out var value) ? value.GetString() ?? name : name;
                    if (name != "default") devices.Add(new(name, description));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is IOException or Win32Exception or JsonException or TimeoutException or InvalidOperationException)
            {
                // PulseAudio's default source also works on PipeWire's PulseAudio compatibility server.
            }
            return devices;
        }
        return await GetFfmpegDevicesAsync(ResolveFfmpeg(), ct);
    }

    private static async Task<IReadOnlyList<DeviceInfo>> GetFfmpegDevicesAsync(string ffmpeg, CancellationToken ct)
    {
        string[] args = OperatingSystem.IsWindows()
            ? new[] { "-hide_banner", "-nostdin", "-list_devices", "true", "-f", "dshow", "-i", "dummy" }
            : new[] { "-hide_banner", "-nostdin", "-f", "avfoundation", "-list_devices", "true", "-i", "" };
        // Device enumeration intentionally exits nonzero on both backends; parse diagnostic output.
        var result = await RunAsync(ffmpeg, args, TimeSpan.FromSeconds(10), ct);
        var devices = new List<DeviceInfo>();
        bool audioSection = false;
        bool pendingAudio = false;
        foreach (string line in result.Stderr.Split('\n'))
        {
            if (OperatingSystem.IsWindows())
            {
                if (line.Contains("DirectShow audio devices", StringComparison.OrdinalIgnoreCase)) { audioSection = true; continue; }
                if (line.Contains("DirectShow video devices", StringComparison.OrdinalIgnoreCase)) { audioSection = false; continue; }
                var quoted = Regex.Match(line, "\"(?<name>.*)\"");
                if (!quoted.Success) continue;
                string name = quoted.Groups["name"].Value;
                if (line.Contains("Alternative name", StringComparison.OrdinalIgnoreCase))
                {
                    if (pendingAudio && devices.Count > 0) devices[^1] = devices[^1] with { Id = name };
                    pendingAudio = false;
                }
                else
                {
                    pendingAudio = line.Contains("(audio)", StringComparison.OrdinalIgnoreCase) ||
                        (audioSection && !line.Contains("(video)", StringComparison.OrdinalIgnoreCase));
                    if (pendingAudio) devices.Add(new(name, name));
                }
            }
            else
            {
                if (line.Contains("AVFoundation audio devices", StringComparison.OrdinalIgnoreCase)) { audioSection = true; continue; }
                if (line.Contains("AVFoundation video devices", StringComparison.OrdinalIgnoreCase)) { audioSection = false; continue; }
                if (!audioSection) continue;
                var match = Regex.Match(line, @"\[(?<id>\d+)\]\s+(?<name>.+?)\s*$");
                if (match.Success) devices.Add(new(match.Groups["id"].Value, match.Groups["name"].Value));
            }
        }
        if (devices.Count == 0)
            throw new InvalidOperationException("No audio capture devices were reported by FFmpeg. " + result.Stderr);
        return devices;
    }

    public static async Task<OwnedAudioProcess> StartAsync(string ffmpeg, RecorderSettings settings, CancellationToken ct)
    {
        EnsurePlatform();
        string device = settings.DeviceId;
        // AVFoundation has no literal "default" input; resolve it to the first enumerated audio device.
        if (string.IsNullOrWhiteSpace(device) || (OperatingSystem.IsMacOS() && device == "default"))
        {
            device = OperatingSystem.IsLinux() ? "default" : (await GetFfmpegDevicesAsync(ffmpeg, ct))[0].Id;
        }
        var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "warning" };
        if (OperatingSystem.IsWindows())
            args.AddRange(new[] { "-f", "dshow", "-audio_buffer_size", "100", "-i", "audio=" + device });
        else if (OperatingSystem.IsLinux())
            args.AddRange(new[] { "-f", "pulse", "-i", device });
        else
        {
            if (!int.TryParse(device, NumberStyles.None, CultureInfo.InvariantCulture, out int index) || index < 0)
                throw new ArgumentException("An AVFoundation audio device ID must be a nonnegative index.");
            args.AddRange(new[] { "-f", "avfoundation", "-i", ":" + device });
        }
        args.AddRange(new[] { "-vn", "-ac", "1", "-ar", settings.SampleRate.ToString(CultureInfo.InvariantCulture),
            "-c:a", "pcm_s16le", "-f", "s16le", "pipe:1" });
        ct.ThrowIfCancellationRequested();
        return new OwnedAudioProcess(ffmpeg, args);
    }

    public static async Task<ProcessResult> RunAsync(string executable, IEnumerable<string> args, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var process = new OwnedAudioProcess(executable, args);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var stdout = new BoundedText(1024 * 1024);
        Task outputTask = stdout.DrainAsync(process.Process.StandardOutput, deadline.Token);
        using var registration = deadline.Token.Register(process.Kill);
        try
        {
            await process.Process.WaitForExitAsync(deadline.Token);
            await Task.WhenAll(outputTask, process.StderrTask).WaitAsync(deadline.Token);
            return new(process.Process.ExitCode, stdout.Text, process.Diagnostics);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"{Path.GetFileName(executable)} exceeded its {timeout.TotalSeconds:0}-second timeout.");
        }
        finally
        {
            process.Kill();
            deadline.Cancel();
            await process.FinishAsync();
            try { await outputTask.WaitAsync(TimeSpan.FromSeconds(1)); }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException or ObjectDisposedException) { }
        }
    }

    private static void EnsurePlatform()
    {
        if (Platform == "unsupported") throw new PlatformNotSupportedException("Capture is supported on Windows, Linux and macOS.");
    }

    internal sealed record ProcessResult(int ExitCode, string Stdout, string Stderr);
}

/// <summary>Owns exactly one child. Never searches for or kills unrelated processes or process trees.</summary>
internal sealed class OwnedAudioProcess : IDisposable
{
    private readonly BoundedText stderr = new(65536);
    private readonly CancellationTokenSource drainStop = new();
    private readonly object gate = new();
    private bool disposed;
    public Process Process { get; }
    public Task StderrTask { get; }
    public string Diagnostics => stderr.Text;

    public OwnedAudioProcess(string executable, IEnumerable<string> args)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        Process = new Process { StartInfo = start };
        try
        {
            if (!Process.Start()) throw new IOException("Could not start " + executable);
            StderrTask = stderr.DrainAsync(Process.StandardError, drainStop.Token);
        }
        catch { Process.Dispose(); drainStop.Dispose(); throw; }
    }

    public void Kill()
    {
        lock (gate)
        {
            if (disposed) return;
            try { if (!Process.HasExited) Process.Kill(entireProcessTree: false); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        }
    }

    public async Task FinishAsync()
    {
        Kill();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await Process.WaitForExitAsync(timeout.Token);
            await StderrTask.WaitAsync(timeout.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException) { }
        finally { drainStop.Cancel(); }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            Kill();
            drainStop.Cancel();
            Process.Dispose();
            drainStop.Dispose();
            disposed = true;
        }
    }
}

internal sealed class BoundedText(int capacity)
{
    private readonly object gate = new();
    private readonly StringBuilder text = new();
    public string Text { get { lock (gate) return text.ToString(); } }

    public async Task DrainAsync(StreamReader reader, CancellationToken ct)
    {
        char[] buffer = new char[2048];
        try
        {
            while (true)
            {
                int count = await reader.ReadAsync(buffer.AsMemory(), ct);
                if (count == 0) return;
                lock (gate)
                {
                    int overflow = text.Length + count - capacity;
                    if (overflow > 0) text.Remove(0, overflow);
                    text.Append(buffer, 0, count);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested) { }
        catch (IOException) when (ct.IsCancellationRequested) { }
    }
}
