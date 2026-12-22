using System.Text.Json.Nodes;
using LiveAgent.Core.Live;

namespace LiveAgent.Core.Agent;

public enum VoiceMode
{
    Off,
    /// <summary>Only how the task ended.</summary>
    Result,
    /// <summary>Also what the model says while it works.</summary>
    All,
}

public interface ISpeaker
{
    /// <summary>Queues 24 kHz 16-bit mono speech of the model.</summary>
    void Play(byte[] pcm);
    /// <summary>Drops what has not been heard yet.</summary>
    void Clear();
    /// <summary>Returns once everything queued has been heard.</summary>
    Task DrainAsync(CancellationToken ct);
    /// <summary>Reads a text with the voice of Windows, for when the model cannot speak.</summary>
    Task SayAsync(string text, CancellationToken ct);
}

/// <summary>
/// Says how the task ended. The result is already settled and shown by then: whatever goes wrong here only means that
/// the voice of Windows reads it instead.
/// </summary>
public sealed class SpokenReport(LiveClient client, TokenMeter meter, ISpeaker speaker, FrameDelivery delivery, Action<string>? status = null, TimeProvider? time = null)
{
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(30);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>No sound for this long means the model will not speak.</summary>
    public TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary><paramref name="finish"/> holds the calls that ended the task; empty when the model did not end it itself.</summary>
    public async Task RunAsync(RunResult result, IReadOnlyList<ToolCall> finish, CancellationToken ct)
    {
        var spoken = finish.Count > 0 && client.Connected && !client.GoAway && meter.Delay() == TimeSpan.Zero
            && await AskModelAsync(result, finish, ct).ConfigureAwait(false);
        await speaker.DrainAsync(ct).ConfigureAwait(false);
        if (spoken) return;
        status?.Invoke("由 Windows 語音朗讀結果");
        await speaker.SayAsync($"任務{(result.Status == RunStatus.Done ? "完成" : "未完成")}。{result.Summary}", ct).ConfigureAwait(false);
    }

    /// <summary>False when nothing was heard or the speech was cut off.</summary>
    private async Task<bool> AskModelAsync(RunResult result, IReadOnlyList<ToolCall> finish, CancellationToken ct)
    {
        var answers = finish.Select((call, i) => (call, i == 0
            ? new JsonObject { ["result"] = $"已記錄，任務結束。現在用一兩句繁體中文口頭告訴使用者結果，不要再呼叫工具。結果：{result.Summary}" }
            : new JsonObject { ["error"] = "任務已結束，這個動作沒有執行。" })).ToList();
        client.SendToolResponse(answers, null, delivery);
        var heard = false;
        var started = _time.GetTimestamp();
        try
        {
            while (_time.GetElapsedTime(started) < Longest)
            {
                if (await client.ReceiveAsync(Patience, ct).ConfigureAwait(false) is not { } inbound) return false;
                if (inbound.Epoch != client.Epoch) continue; // left over from before the task ended
                var message = inbound.Message;
                if (message.Usage is { } usage) meter.Record(inbound.Epoch, usage);
                if (!string.IsNullOrWhiteSpace(message.Transcript)) status?.Invoke("模型：" + message.Transcript.Trim());
                if (message.Audio is { } audio)
                {
                    heard = true;
                    speaker.Play(audio);
                }
                if (message.TurnComplete || message.GenerationComplete || message.ToolCalls.Count > 0) return heard;
            }
            return heard;
        }
        catch (LiveClosedException) { return false; }
    }
}
