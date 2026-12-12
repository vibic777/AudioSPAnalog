using System.Buffers.Binary;

namespace AudioSPAnalog;

/// <summary>Single-consumer, device-independent mono s16le processor. Calls may end on any byte.
/// Signal detection uses fixed 10 ms RMS windows, independent of caller chunk sizes.
/// Finalized callbacks run synchronously and must not block.</summary>
public sealed class PcmRecordingSession : IDisposable
{
    private readonly RecorderSettings settings;
    private readonly string folder;
    private readonly string mode;
    private readonly byte[] analysis;
    private readonly PcmRing preRoll;
    private readonly PcmRing tail;
    private readonly long silenceFrames;
    private readonly long fileFrameLimit;
    private int analysisBytes;
    private bool signalRun;
    private bool intervalStarted;
    private bool disposed;
    private bool faulted;
    private WavePartWriter? writer;

    public PcmRecordingSession(RecorderSettings settings, string outputFolder,
        Action<string, RecorderSettings>? onFinalized = null)
    {
        var error = RecorderSettings.Validate(settings);
        if (error is not null) throw new ArgumentException(error, nameof(settings));
        ArgumentException.ThrowIfNullOrWhiteSpace(outputFolder);
        this.settings = settings with { };
        folder = Path.GetFullPath(outputFolder);
        mode = settings.Mode.ToLowerInvariant();
        Directory.CreateDirectory(folder);
        analysis = new byte[Math.Max(1, settings.SampleRate / 100) * 2];
        preRoll = new PcmRing((int)((long)settings.SampleRate * settings.PreRollMs / 1000) * 2);
        silenceFrames = (long)Math.Ceiling(settings.SampleRate * settings.SilenceSeconds);
        tail = new PcmRing(mode == "interval" ? 0 : checked((int)silenceFrames * 2));
        // Bound the whole file, not just the RIFF chunk, below 4 GiB.
        const long riffLimit = (uint.MaxValue - 44L) / 2;
        fileFrameLimit = settings.MaxFileMinutes == 0 ? riffLimit :
            Math.Min(riffLimit, Math.Max(1, (long)Math.Floor(settings.SampleRate * 60d * settings.MaxFileMinutes)));
        if (onFinalized is not null) FileFinalized += onFinalized;
    }

    public double LevelDb { get; private set; } = -100;
    public bool Recording => !disposed && !faulted && (intervalStarted || signalRun);
    public string? CurrentFile => writer?.PartPath;
    public long ClipsSaved { get; private set; }
    public event Action<string, RecorderSettings>? FileFinalized;

    public void Process(ReadOnlySpan<byte> pcm)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (faulted) throw new InvalidOperationException("This PCM session has failed.");
        try
        {
            while (!pcm.IsEmpty)
            {
                int take = Math.Min(analysis.Length - analysisBytes, pcm.Length);
                pcm[..take].CopyTo(analysis.AsSpan(analysisBytes));
                analysisBytes += take;
                pcm = pcm[take..];
                if (analysisBytes != analysis.Length) continue;
                analysisBytes = 0;
                ProcessWindow(analysis);
            }
        }
        catch { faulted = true; throw; }
    }

    private void ProcessWindow(ReadOnlySpan<byte> pcm)
    {
        double energy = 0;
        for (int i = 0; i < pcm.Length; i += 2)
        {
            double sample = BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(i, 2)) / 32768d;
            energy += sample * sample;
        }
        LevelDb = Math.Clamp(20 * Math.Log10(Math.Max(1e-5, Math.Sqrt(energy / (pcm.Length / 2)))), -100, 0);
        // Digital silence must not trigger even with a -100 dB threshold.
        bool signal = energy > 0 && LevelDb >= settings.ThresholdDb;
        if (mode == "interval" && intervalStarted)
        {
            WritePcm(pcm);
            return;
        }
        if (signal)
        {
            if (!signalRun)
            {
                signalRun = true;
                intervalStarted = mode == "interval";
                preRoll.DrainTo(this);
            }
            tail.DrainTo(this);
            WritePcm(pcm);
            return;
        }
        if (!signalRun)
        {
            preRoll.Append(pcm);
            return;
        }

        int remaining = checked((int)(silenceFrames * 2 - tail.Count));
        int take = Math.Min(remaining, pcm.Length);
        tail.Append(pcm[..take]);
        if (tail.Count < silenceFrames * 2) return;

        signalRun = false;
        if (mode == "clips")
        {
            // Clips retain exactly the configured trailing silence, then close.
            tail.DrainTo(this);
            CloseFile();
        }
        else
        {
            // Continuous mode removes long gaps; only an upcoming onset's pre-roll is kept.
            tail.CopyTo(preRoll);
            tail.Clear();
        }
        // Only unwritten samples enter pre-roll: never duplicate a clip's trailing samples.
        preRoll.Append(pcm[take..]);
    }

    private void WritePcm(ReadOnlySpan<byte> pcm)
    {
        while (!pcm.IsEmpty)
        {
            writer ??= new WavePartWriter(folder, settings.SampleRate);
            int take = (int)Math.Min(pcm.Length, (fileFrameLimit - writer.Frames) * 2);
            writer.Write(pcm[..take]);
            pcm = pcm[take..];
            if (writer.Frames == fileFrameLimit) CloseFile();
        }
    }

    private void CloseFile()
    {
        var finished = writer;
        writer = null;
        if (finished is null) return;
        string path = finished.FinalizeFile();
        ClipsSaved++;
        FileFinalized?.Invoke(path, settings);
    }

    public void Dispose()
    {
        if (disposed) return;
        try
        {
            if (!faulted)
            {
                // Flush a partial detection window; an unmatched final byte is not a PCM frame.
                int completeBytes = analysisBytes & ~1;
                analysisBytes = 0;
                if (completeBytes > 0) ProcessWindow(analysis.AsSpan(0, completeBytes));
                tail.DrainTo(this); // Short silence at Stop belongs to the recording.
            }
        }
        finally
        {
            disposed = true;
            signalRun = intervalStarted = false;
            preRoll.Clear();
            tail.Clear();
            CloseFile();
        }
    }

    private sealed class PcmRing(int capacity)
    {
        private readonly byte[] data = new byte[capacity];
        private int start;
        public int Count { get; private set; }

        public void Append(ReadOnlySpan<byte> pcm)
        {
            if (data.Length == 0 || pcm.IsEmpty) return;
            if (pcm.Length >= data.Length)
            {
                pcm[^data.Length..].CopyTo(data);
                start = 0;
                Count = data.Length;
                return;
            }
            int discard = Math.Max(0, Count + pcm.Length - data.Length);
            start = (start + discard) % data.Length;
            Count -= discard;
            int end = (start + Count) % data.Length;
            int first = Math.Min(pcm.Length, data.Length - end);
            pcm[..first].CopyTo(data.AsSpan(end));
            pcm[first..].CopyTo(data);
            Count += pcm.Length;
        }

        public void DrainTo(PcmRecordingSession session)
        {
            int first = Math.Min(Count, data.Length - start);
            int second = Count - first;
            int oldStart = start;
            Clear();
            session.WritePcm(data.AsSpan(oldStart, first));
            session.WritePcm(data.AsSpan(0, second));
        }

        public void CopyTo(PcmRing other)
        {
            int first = Math.Min(Count, data.Length - start);
            other.Append(data.AsSpan(start, first));
            other.Append(data.AsSpan(0, Count - first));
        }

        public void Clear() { start = 0; Count = 0; }
    }

    private sealed class WavePartWriter
    {
        private readonly FileStream stream;
        private readonly int sampleRate;
        private readonly string finalPath;
        public string PartPath { get; }
        public long Frames { get; private set; }

        public WavePartWriter(string folder, int sampleRate)
        {
            this.sampleRate = sampleRate;
            finalPath = Path.Combine(folder, $"radio_{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}.wav");
            PartPath = finalPath + ".part";
            stream = new FileStream(PartPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536);
            try { WriteHeader(0); }
            catch { stream.Dispose(); throw; }
        }

        public void Write(ReadOnlySpan<byte> pcm)
        {
            stream.Write(pcm);
            Frames += pcm.Length / 2;
        }

        private void WriteHeader(uint bytes)
        {
            Span<byte> header = stackalloc byte[44];
            header.Clear();
            "RIFF"u8.CopyTo(header);
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..], bytes + 36);
            "WAVEfmt "u8.CopyTo(header[8..]);
            BinaryPrimitives.WriteUInt32LittleEndian(header[16..], 16);
            BinaryPrimitives.WriteUInt16LittleEndian(header[20..], 1);
            BinaryPrimitives.WriteUInt16LittleEndian(header[22..], 1);
            BinaryPrimitives.WriteUInt32LittleEndian(header[24..], (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(header[28..], (uint)sampleRate * 2);
            BinaryPrimitives.WriteUInt16LittleEndian(header[32..], 2);
            BinaryPrimitives.WriteUInt16LittleEndian(header[34..], 16);
            "data"u8.CopyTo(header[36..]);
            BinaryPrimitives.WriteUInt32LittleEndian(header[40..], bytes);
            stream.Position = 0;
            stream.Write(header);
        }

        public string FinalizeFile()
        {
            try
            {
                // If a write failed part-way, exclude any unaccounted bytes from a salvaged WAV.
                stream.SetLength(44 + Frames * 2);
                WriteHeader(checked((uint)(Frames * 2)));
                stream.Flush(flushToDisk: true);
            }
            finally { stream.Dispose(); }
            if (Frames == 0)
            {
                File.Delete(PartPath);
                throw new IOException("No complete PCM frames were written; no recording was published.");
            }
            File.Move(PartPath, finalPath); // Same-directory atomic publication; never overwrite.
            return finalPath;
        }
    }
}
