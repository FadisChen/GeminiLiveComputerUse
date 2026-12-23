using LiveAgent.Core.Agent;
using NAudio.Wave;
using Windows.Media.SpeechSynthesis;

namespace LiveAgent.Windows;

/// <summary>
/// Records the default microphone into memory, never to a file. Created when the user starts to speak and stopped when
/// they let go; used from one thread.
/// </summary>
public sealed class Microphone : IDisposable
{
    public static readonly TimeSpan Longest = TimeSpan.FromSeconds(60);

    private readonly MemoryStream _heard = new();
    private readonly WaveInEvent _input;

    /// <summary><paramref name="level"/> gets the loudness of each piece, 0 to 1, on the thread that created this.</summary>
    public Microphone(Action<double> level)
    {
        _input = new WaveInEvent { DeviceNumber = -1, WaveFormat = new WaveFormat(SpokenInput.Rate, 16, 1), BufferMilliseconds = 50 };
        _input.DataAvailable += (_, e) =>
        {
            var room = (int)(Longest.TotalSeconds * SpokenInput.Rate * 2 - _heard.Length);
            if (room > 0) lock (_heard) _heard.Write(e.Buffer, 0, Math.Min(room, e.BytesRecorded));
            level(SpokenInput.Peak(e.Buffer.AsSpan(0, e.BytesRecorded)) / (double)short.MaxValue);
        };
        try { _input.StartRecording(); }
        catch (Exception e) when (e is NAudio.MmException or InvalidOperationException)
        {
            _input.Dispose();
            throw new CommandException("無法使用麥克風：" + e.Message);
        }
    }

    public byte[] Stop()
    {
        _input.StopRecording();
        lock (_heard) return _heard.ToArray();
    }

    public void Dispose() => _input.Dispose();
}

/// <summary>A sentence spoken by the voice of Windows, as the microphone would have recorded it; for tests without a person.</summary>
public static class SynthesizedSpeech
{
    public static async Task<byte[]> RecordAsync(string text, CancellationToken ct)
    {
        using var synthesizer = new SpeechSynthesizer();
        synthesizer.Voice = SpeechSynthesizer.AllVoices.FirstOrDefault(v => v.Language == "zh-TW")
            ?? throw new CommandException("Windows 沒有安裝台灣中文語音。");
        using var speech = await synthesizer.SynthesizeTextToStreamAsync(text).AsTask(ct).ConfigureAwait(false);
        using var wave = new WaveFileReader(speech.AsStreamForRead());
        var samples = wave.ToSampleProvider();
        if (samples.WaveFormat.Channels == 2) samples = samples.ToMono();
        var converted = new NAudio.Wave.SampleProviders.WdlResamplingSampleProvider(samples, SpokenInput.Rate).ToWaveProvider16();
        using var all = new MemoryStream();
        var buffer = new byte[3200];
        int read;
        while ((read = converted.Read(buffer, 0, buffer.Length)) > 0) all.Write(buffer, 0, read);
        return all.ToArray();
    }
}
