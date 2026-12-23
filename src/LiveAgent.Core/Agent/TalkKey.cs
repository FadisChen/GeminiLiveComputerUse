namespace LiveAgent.Core.Agent;

public enum TalkEvent
{
    /// <summary>The key went down: start listening at once, so that the first word is not lost.</summary>
    Start,
    /// <summary>It was only tapped: drop what was heard and let the user type instead.</summary>
    Tap,
    /// <summary>It was held and let go: what was heard is the instruction.</summary>
    Send,
}

/// <summary>
/// Hold-to-talk on one key. Keys sent by programs never count, so the model cannot speak for the user. Called from the
/// keyboard hook; <see cref="Enabled"/> from anywhere.
/// </summary>
public sealed class TalkKey(int key, TimeProvider? time = null)
{
    private static readonly TimeSpan Tap = TimeSpan.FromMilliseconds(300);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private bool _down;
    private bool _taken;
    private long _since;

    /// <summary>While false the key belongs to the app in front.</summary>
    public volatile bool Enabled = true;

    /// <summary>Whether the app in front must not see the key, and what it means, if anything.</summary>
    public (bool Take, TalkEvent? Event) OnKey(int pressed, bool down, bool injected)
    {
        if (injected || pressed != key) return (false, null);
        if (down)
        {
            // Auto-repeat, or a key that was already held when this became enabled.
            if (_down) return (_taken, null);
            _down = true;
            if (!Enabled) return (false, null);
            _taken = true;
            _since = _time.GetTimestamp();
            return (true, TalkEvent.Start);
        }
        _down = false;
        if (!_taken) return (false, null);
        _taken = false;
        return (true, _time.GetElapsedTime(_since) < Tap ? TalkEvent.Tap : TalkEvent.Send);
    }
}

/// <summary>What the microphone recorded: PCM, 16 kHz, 16-bit, mono.</summary>
public static class SpokenInput
{
    public const int Rate = 16_000;
    private const int Loud = 800;

    /// <summary>False for a recording that is too short or silent: nothing is sent then, so nothing can be made up from it.</summary>
    public static bool Audible(byte[] pcm) => pcm.Length >= Rate * 2 * 4 / 10 && Peak(pcm) >= Loud;

    /// <summary>The loudest sample, 0 to 32767.</summary>
    public static int Peak(ReadOnlySpan<byte> pcm)
    {
        var peak = 0;
        for (var i = 0; i + 1 < pcm.Length; i += 2)
            peak = Math.Max(peak, Math.Min(Math.Abs((int)(short)(pcm[i] | pcm[i + 1] << 8)), short.MaxValue));
        return peak;
    }
}
