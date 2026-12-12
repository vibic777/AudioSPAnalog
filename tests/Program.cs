using System.Buffers.Binary;
using System.Text.Json;
using AudioSPAnalog;

var root = Path.Combine(Path.GetTempPath(), "audiosp-tests-" + Guid.NewGuid().ToString("N"));
Environment.SetEnvironmentVariable("AUDIOSP_DATA_DIR", root);
Directory.CreateDirectory(root);
var failures = 0;

void Check(string name, Action test)
{
    try
    {
        test();
        Console.WriteLine("PASS " + name);
    }
    catch (Exception ex)
    {
        failures++;
        Console.WriteLine("FAIL " + name + ": " + ex.Message);
    }
}

static byte[] Pcm(double seconds, int sampleRate, double amplitude)
{
    int frames = (int)Math.Round(seconds * sampleRate);
    var bytes = new byte[frames * 2];
    for (int i = 0; i < frames; i++)
    {
        double phase = 2 * Math.PI * 440 * i / sampleRate;
        short value = (short)Math.Round(Math.Sin(phase) * amplitude * short.MaxValue);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2, 2), value);
    }
    return bytes;
}

static byte[] Silence(double seconds, int sampleRate) => new byte[(int)Math.Round(seconds * sampleRate) * 2];

string Folder(string name)
{
    string path = Path.Combine(root, name);
    Directory.CreateDirectory(path);
    return path;
}

static RecorderSettings Settings(string mode = "clips", double silence = 0.1, double threshold = -30) => new(
    DeviceId: "test", OutputFolder: "recordings", Format: "WAV", SampleRate: 16000, Bits: 16,
    Mp3BitrateKbps: 64, ThresholdDb: threshold, SilenceSeconds: silence, MaxFileMinutes: 0,
    PreRollMs: 100, Mode: mode);

static void ValidateWav(string path, int sampleRate)
{
    byte[] bytes = File.ReadAllBytes(path);
    if (bytes.Length < 44) throw new Exception("WAV is shorter than its header.");
    if (System.Text.Encoding.ASCII.GetString(bytes, 0, 4) != "RIFF") throw new Exception("Missing RIFF."); 
    if (System.Text.Encoding.ASCII.GetString(bytes, 8, 4) != "WAVE") throw new Exception("Missing WAVE.");
    if (BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(20, 2)) != 1) throw new Exception("Not PCM.");
    if (BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(22, 2)) != 1) throw new Exception("Not mono.");
    if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(24, 4)) != sampleRate) throw new Exception("Wrong sample rate.");
    if (BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(34, 2)) != 16) throw new Exception("Wrong bit depth.");
    uint data = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(40, 4));
    if (data != bytes.Length - 44) throw new Exception($"Data chunk {data} does not match file size {bytes.Length}.");
    if (data == 0) throw new Exception("No audio data.");
}

Check("settings validation accepts defaults", () =>
{
    if (new RecorderSettings().Validate() is not null) throw new Exception("Default settings rejected.");
    if (RecorderSettings.Validate(Settings("interval", 2)) is not null) throw new Exception("Valid settings rejected.");
});

Check("settings validation rejects out-of-range values", () =>
{
    foreach (var invalid in new[]
    {
        new RecorderSettings(SampleRate: 0),
        new RecorderSettings(SampleRate: 12345),
        new RecorderSettings(Bits: 24),
        new RecorderSettings(OutputFolder: ""),
        new RecorderSettings(OutputFolder: "  "),
        new RecorderSettings(Mode: "unknown"),
        new RecorderSettings(Format: "AAC"),
        new RecorderSettings(ThresholdDb: 1),
        new RecorderSettings(ThresholdDb: double.NaN),
        new RecorderSettings(SilenceSeconds: -1),
        new RecorderSettings(SilenceSeconds: 61),
        new RecorderSettings(MaxFileMinutes: 1441),
        new RecorderSettings(PreRollMs: 10001),
        new RecorderSettings(Mp3BitrateKbps: 321),
        new RecorderSettings(DeviceId: null!)
    })
    {
        if (invalid.Validate() is null) throw new Exception("Accepted invalid settings: " + JsonSerializer.Serialize(invalid));
    }
});

Check("settings normalize case and whitespace", () =>
{
    var normalized = new RecorderSettings(DeviceId: " dev ", OutputFolder: " rec ", Format: "mp3", Mode: "INTERVAL").Normalize();
    if (normalized.DeviceId != "dev" || normalized.OutputFolder != "rec" || normalized.Format != "MP3" || normalized.Mode != "interval")
        throw new Exception("Normalization failed: " + JsonSerializer.Serialize(normalized));
});

Check("app state persists settings atomically", () =>
{
    var state = new AppState();
    state.Update(Settings("interval", 3));
    var reloaded = new AppState();
    if (reloaded.Settings.Mode != "interval" || reloaded.Settings.SilenceSeconds != 3)
        throw new Exception("Settings did not persist.");
    if (!File.Exists(Path.Combine(root, "config.json"))) throw new Exception("config.json missing.");
});

Check("relative recordings folder resolves under data root", () =>
{
    string resolved = AppState.ResolveOutputFolder(Settings());
    if (!resolved.StartsWith(Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase))
        throw new Exception("Relative folder escaped data root: " + resolved);
});

Check("clips mode finalizes one file after configured silence", () =>
{
    string folder = Folder("clips");
    int finalized = 0;
    string? last = null;
    var session = new PcmRecordingSession(Settings("clips", 0.1), folder, (path, _) => { finalized++; last = path; });
    session.Process(Pcm(0.5, 16000, 0.2));
    session.Process(Silence(0.25, 16000));
    if (finalized != 1) throw new Exception("Expected one finalized clip, got " + finalized);
    if (session.ClipsSaved != 1) throw new Exception("ClipsSaved mismatch.");
    session.Dispose();
    if (last is null) throw new Exception("No final path reported.");
    ValidateWav(last, 16000);
    if (File.Exists(last + ".part")) throw new Exception("Part file left behind.");
});

Check("clips mode keeps a short silence at Dispose", () =>
{
    string folder = Folder("clips-tail");
    var session = new PcmRecordingSession(Settings("clips", 2), folder);
    session.Process(Pcm(0.3, 16000, 0.2));
    session.Process(Silence(0.1, 16000));
    if (session.ClipsSaved != 0) throw new Exception("Clip closed too early.");
    session.Dispose();
    string[] files = Directory.GetFiles(folder, "*.wav");
    if (files.Length != 1) throw new Exception("Expected one file after Dispose.");
    ValidateWav(files[0], 16000);
});

Check("digital silence never triggers even at -100 dB", () =>
{
    string folder = Folder("silence");
    var session = new PcmRecordingSession(Settings("clips", 0.1, -100), folder);
    session.Process(Silence(1, 16000));
    session.Dispose();
    if (session.ClipsSaved != 0) throw new Exception("Silence triggered a recording.");
    if (Directory.GetFiles(folder).Length != 0) throw new Exception("A file was written for silence.");
});

Check("continuous mode drops long pauses and closes on Dispose", () =>
{
    string folder = Folder("continuous");
    var session = new PcmRecordingSession(Settings("continuous", 0.2), folder);
    session.Process(Pcm(0.3, 16000, 0.2));
    session.Process(Silence(0.6, 16000));
    session.Process(Pcm(0.3, 16000, 0.2));
    session.Dispose();
    string[] files = Directory.GetFiles(folder, "*.wav");
    if (files.Length != 1) throw new Exception("Expected one continuous file, got " + files.Length);
    ValidateWav(files[0], 16000);
    long framed = new FileInfo(files[0]).Length - 44;
    long all = (long)((0.3 + 0.6 + 0.3) * 16000 * 2);
    if (framed >= all) throw new Exception("Long pause was not removed.");
});

Check("interval mode keeps silence after the first trigger", () =>
{
    string folder = Folder("interval");
    var session = new PcmRecordingSession(Settings("interval", 0.2), folder);
    session.Process(Pcm(0.2, 16000, 0.2));
    session.Process(Silence(0.5, 16000));
    if (!session.Recording) throw new Exception("Interval mode reported idle while recording.");
    session.Dispose();
    string[] files = Directory.GetFiles(folder, "*.wav");
    if (files.Length != 1) throw new Exception("Expected one interval file.");
    ValidateWav(files[0], 16000);
});

Check("byte-at-a-time input matches aligned input", () =>
{
    string folder = Folder("chunked");
    var session = new PcmRecordingSession(Settings("clips", 0.05), folder);
    foreach (byte value in Pcm(0.1, 16000, 0.2)) session.Process(new[] { value });
    session.Process(Silence(0.1, 16000));
    session.Dispose();
    string[] files = Directory.GetFiles(folder, "*.wav");
    if (files.Length != 1) throw new Exception("Chunked processing did not finalize exactly one file.");
    ValidateWav(files[0], 16000);
});

Check("clips mode includes configured pre-roll", () =>
{
    string folder = Folder("preroll");
    var session = new PcmRecordingSession(Settings("clips", 0.1) with { PreRollMs = 200 }, folder);
    session.Process(Silence(0.3, 16000));
    session.Process(Pcm(0.2, 16000, 0.2));
    session.Dispose();
    string file = Directory.GetFiles(folder, "*.wav").Single();
    ValidateWav(file, 16000);
    long frames = (new FileInfo(file).Length - 44) / 2;
    long expected = (long)((0.2 + 0.2) * 16000);
    if (Math.Abs(frames - expected) > 1600) throw new Exception($"Pre-roll missing: {frames} frames, expected about {expected}.");
});

Check("max file duration splits without losing frames", () =>
{
    string folder = Folder("split");
    var session = new PcmRecordingSession(Settings("clips", 0.1) with { MaxFileMinutes = 0.001, PreRollMs = 0 }, folder);
    session.Process(Pcm(0.5, 16000, 0.2));
    session.Process(Silence(0.2, 16000));
    session.Dispose();
    string[] files = Directory.GetFiles(folder, "*.wav");
    if (files.Length < 2) throw new Exception("Expected the recording to split, got " + files.Length);
    long frames = 0;
    foreach (string file in files)
    {
        ValidateWav(file, 16000);
        long data = new FileInfo(file).Length - 44;
        if (data > 0.001 * 60 * 16000 * 2) throw new Exception("Split file exceeds the configured duration.");
        frames += data / 2;
    }
    if (frames < 0.5 * 16000) throw new Exception("Frames lost while splitting: " + frames);
});

try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }

if (failures > 0)
{
    Console.Error.WriteLine($"{failures} test(s) failed.");
    return 1;
}
Console.WriteLine("All PCM regression tests passed.");
return 0;
