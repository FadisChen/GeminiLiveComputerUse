namespace LiveAgent.Core.Live;

public enum QuotaCounting { Unknown, WholeContext, OnlyNew }

/// <summary>What "probe tokens" concludes from the usage of consecutive turns that ran without pacing.</summary>
public sealed record TokenReport(int PerFrame, int MaxPrompt, int Compressions, long BusiestRecounted, long BusiestAdded,
    double AverageTurn, QuotaCounting Counting, double StepsPerMinute)
{
    public const int FreeTokensPerMinute = 65_000;

    public static TokenReport Analyze(IReadOnlyList<(DateTime At, Usage Usage)> turns, TimeSpan elapsed, bool quotaHit)
    {
        static int Images(Usage u) => u.PromptOf("IMAGE") + u.PromptOf("VIDEO");
        var perFrame = turns.Zip(turns.Skip(1), (a, b) => Images(b.Usage) - Images(a.Usage)).Where(d => d > 0).Order().ToList();

        // Busiest minute, counted both ways.
        long recounted = 0, added = 0;
        for (var i = 0; i < turns.Count; i++)
        {
            var window = turns.Skip(i).TakeWhile(t => t.At - turns[i].At < TimeSpan.FromSeconds(60)).ToList();
            recounted = Math.Max(recounted, window.Sum(t => (long)t.Usage.Total));
            added = Math.Max(added, window[0].Usage.Total + window.Zip(window.Skip(1), (a, b) => (long)Math.Max(0, b.Usage.Prompt - a.Usage.Prompt)).Sum());
        }

        var counting = quotaHit
            ? added < FreeTokensPerMinute * 0.8 ? QuotaCounting.WholeContext : QuotaCounting.Unknown
            : recounted > FreeTokensPerMinute * 1.2 ? QuotaCounting.OnlyNew : QuotaCounting.Unknown;
        var average = turns.Average(t => t.Usage.Total);
        // Only turns beyond the limit show that a faster pace is possible; otherwise assume the slower way of counting.
        var rate = quotaHit || recounted <= FreeTokensPerMinute ? FreeTokensPerMinute / average : turns.Count / elapsed.TotalMinutes;
        return new(perFrame.Count > 0 ? perFrame[perFrame.Count / 2] : 0, turns.Max(t => t.Usage.Prompt),
            turns.Zip(turns.Skip(1), (a, b) => b.Usage.Prompt < a.Usage.Prompt * 0.75).Count(x => x), recounted, added, average, counting, rate);
    }
}
