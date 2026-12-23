using LiveAgent.Core.Agent;
using NAudio.Wave;
using Windows.Media.SpeechSynthesis;

namespace LiveAgent.Windows;

/// <summary>The default sound device. Without a working one there is no sound, and the task is not affected.</summary>
public sealed class WindowsSpeaker(Action<string> log) : ISpeaker, IDisposable
{
    private static readonly TimeSpan Stalled = TimeSpan.FromSeconds(3);
    private readonly Lock _lock = new();
    private WaveOutEvent? _device;
    private BufferedWaveProvider? _queue;
    private bool _failed;

    public void Play(byte[] pcm)
    {
        lock (_lock)
        {
            if (_failed) return;
            try
            {
                if (_device is null)
                {
                    _queue = new BufferedWaveProvider(new WaveFormat(24000, 16, 1)) { BufferDuration = TimeSpan.FromMinutes(2), DiscardOnBufferOverflow = true };
                    _device = new WaveOutEvent();
                    _device.Init(_queue);
                    _device.Play();
                }
                _queue!.AddSamples(pcm, 0, pcm.Length);
            }
            catch (Exception e) when (IsDeviceFailure(e)) { Fail(e); }
        }
    }

    private void Clear()
    {
        lock (_lock) _queue?.ClearBuffer();
    }

    public async Task DrainAsync(CancellationToken ct)
    {
        var last = -1;
        var since = Environment.TickCount64;
        try
        {
            while (true)
            {
                int left;
                lock (_lock) left = _queue?.BufferedBytes ?? 0;
                if (left == 0) break;
                // A device that was unplugged takes nothing any more.
                if (left != last) (last, since) = (left, Environment.TickCount64);
                else if (Environment.TickCount64 - since > Stalled.TotalMilliseconds) { Clear(); return; }
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
            if (last > 0) await Task.Delay(400, ct).ConfigureAwait(false); // still inside the device
        }
        catch (OperationCanceledException) { Clear(); throw; }
    }

    public async Task SayAsync(string text, CancellationToken ct)
    {
        if (_failed) return;
        try
        {
            using var synthesizer = new SpeechSynthesizer();
            var voices = SpeechSynthesizer.AllVoices;
            var voice = voices.FirstOrDefault(v => v.Language == "zh-TW") ?? voices.FirstOrDefault(v => v.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase));
            if (voice is null) { log("Windows 沒有安裝中文語音，結果只顯示文字"); return; }
            synthesizer.Voice = voice;
            using var speech = await synthesizer.SynthesizeTextToStreamAsync(text).AsTask(ct).ConfigureAwait(false);
            using var wave = new WaveFileReader(speech.AsStreamForRead());
            using var device = new WaveOutEvent();
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            device.PlaybackStopped += (_, _) => stopped.TrySetResult();
            device.Init(wave);
            device.Play();
            await stopped.Task.WaitAsync(wave.TotalTime + Stalled, ct).ConfigureAwait(false);
        }
        catch (TimeoutException) { }
        catch (Exception e) when (IsDeviceFailure(e)) { lock (_lock) Fail(e); }
    }

    private static bool IsDeviceFailure(Exception e) =>
        e is NAudio.MmException or System.Runtime.InteropServices.COMException or InvalidOperationException or FormatException or IOException;

    private void Fail(Exception e)
    {
        _failed = true;
        log("無法播放聲音：" + e.Message);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _failed = true;
            _device?.Dispose();
            _device = null;
        }
    }
}
