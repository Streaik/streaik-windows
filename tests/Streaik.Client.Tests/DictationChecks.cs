using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Streaik.Client;

internal static class DictationChecks
{
    public static async Task RunAsync(CancellationToken token)
    {
        PreferencesRoundTrip();
        SelectTarget();
        Check(Dictation.Insert("Keep this, please", 5, 4, " that ", out var caret) == "Keep that, please" && caret == 9, "dictation replaces only the selection");
        Check(Dictation.Insert("Keep", 4, 0, "this", out caret) == "Keep this" && caret == 9, "dictation adds spacing at the caret");
        Check(Dictation.Insert("Keep this", 5, 4, " ", out _) == "Keep this", "empty transcripts leave the selection untouched");
        await RecordAsync(token);
    }

    private static void PreferencesRoundTrip()
    {
        var path = Directory.CreateTempSubdirectory("streaik-dictation-").FullName;
        try
        {
            var state = new LocalState(path);
            var settingsPath = Path.Combine(path, "settings.json");
            Check(state.ReadPreferences().Dictate == DictationMode.Windows, "Windows is the fresh-install default");
            foreach (var (value, mode) in new[] { ("true", DictationMode.Windows), ("false", DictationMode.Off), ("\"invalid\"", DictationMode.Windows) })
            {
                File.WriteAllText(settingsPath, $$"""{"dictate":{{value}},"theme":"Dark"}""");
                var previous = state.ReadPreferences();
                Check(previous.Dictate == mode && previous.Theme == "Dark", "legacy or unknown modes preserve unrelated settings");
                state.Save(previous);
                Check(state.ReadPreferences().Dictate == mode, "migrated mode persists");
            }
            state.Save(new() { Dictate = DictationMode.Transcriptions });
            Check(state.ReadPreferences().Dictate == DictationMode.Transcriptions, "opt-in transcription mode persists");
        }
        finally { Directory.Delete(path, recursive: true); }
    }

    private static void SelectTarget()
    {
        var file = Model("openai/gpt-transcribe", "realtime");
        var live = Model("openai/gpt-live-transcribe", "realtime");
        var other = Model("openai/whisper-1");
        using var sample = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "app-agents.json"));
        var agents = AppAgentCatalog.Read(sample);
        var assigned = agents.Resolve(AppAgentRole.Transcription, new Dictionary<string, AppAgentChoice>())!;
        Check(Dictation.ComposerModel(assigned, [live, file]) == file, "bundled model remains recorded on Windows; do not use unassigned models");
        var ordered = assigned with { Definition = assigned.Definition with { Models = [new(file.Id), new(live.Id), new(other.Id)] } };
        Check(Dictation.ComposerModel(ordered, [other, live, file]) == live, "a compatible live assignment takes priority");
        Check(Dictation.ComposerModel(ordered, [other, live with { Tags = [] }, file]) == file, "fall back when live capability is missing");
        Check(Dictation.ComposerModel(ordered, [other]) == other && Dictation.ComposerModel(assigned, [other]) is null
            && Dictation.ComposerModel(null, [file]) is null, "allow an assigned transcription model without tags, but never an unassigned model");
        Check(!Dictation.CanRecordFile(TranscriptionRoute.ApiStream, live) && Dictation.CanRecordFile(TranscriptionRoute.ApiStream, file)
            && Dictation.RecordingRoute(TranscriptionRoute.ApiStream) == TranscriptionRoute.ApiTranscriptions
            && Dictation.RecordingRoute(TranscriptionRoute.AudioTranscriptions) == TranscriptionRoute.AudioTranscriptions,
            "the transcription mic uses a non-streaming file route and excludes live models");
    }

    private static async Task RecordAsync(CancellationToken token)
    {
        using var stop = new CancellationTokenSource();
        var source = new FakeCapture();
        var recording = MicrophoneRecording.RecordAsync(source, 64, stop.Token, token);
        source.Frames.Writer.TryWrite(new byte[] { 1, 2, 3, 4 });
        stop.Cancel();
        var wave = await recording.WaitAsync(token);
        Check(source.Stopped && source.Disposed && source.Rate == 16000, "graceful stop drains and releases the microphone");
        Check(wave.Length == 48 && wave.Span[..4].SequenceEqual("RIFF"u8) && BinaryPrimitives.ReadInt32LittleEndian(wave.Span[40..]) == 4
            && wave.Span[44..].SequenceEqual(new byte[] { 1, 2, 3, 4 }), "WAV header and PCM match");

        source = new();
        source.Frames.Writer.TryWrite(new byte[8]);
        wave = await MicrophoneRecording.RecordAsync(source, 49, CancellationToken.None, token).WaitAsync(token);
        Check(wave.Length == 48 && source.Disposed, "upload limit is enforced at a complete PCM sample");

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        source = new();
        recording = MicrophoneRecording.RecordAsync(source, 64, CancellationToken.None, cancel.Token);
        cancel.Cancel();
        try { await recording.WaitAsync(token); throw new InvalidOperationException("Cancelled recording unexpectedly returned audio."); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Check(source.Disposed, "cancellation releases the microphone without returning audio");

        source = new();
        source.Frames.Writer.TryWrite(new byte[1]);
        try { await MicrophoneRecording.RecordAsync(source, 64, CancellationToken.None, token); throw new InvalidOperationException("Invalid PCM unexpectedly returned audio."); }
        catch (InvalidDataException) { }
        Check(source.Disposed, "invalid audio releases the microphone");
    }

    private static CatalogItem Model(string id, params string[] tags) => new(id, id, null, [], "transcription") { Tags = tags };
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class FakeCapture : IPcmAudioSource, IPcmAudioCapture
    {
        public Channel<ReadOnlyMemory<byte>> Frames { get; } = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        public bool Stopped, Disposed;
        public int Rate;
        public ValueTask<IPcmAudioCapture> StartAsync(int sampleRate, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Rate = sampleRate; return ValueTask.FromResult<IPcmAudioCapture>(this); }
        public void Stop() { Stopped = true; Frames.Writer.TryComplete(); }
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAsync([EnumeratorCancellation] CancellationToken token)
        { await foreach (var frame in Frames.Reader.ReadAllAsync(token)) yield return frame; }
        public ValueTask DisposeAsync() { Disposed = true; Frames.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }
}
