namespace LiveAgent.Core.Agent;

public sealed record ActionResult(bool Ok, string Message)
{
    public bool Uncertain { get; init; }
    public static ActionResult Done(string message) => new(true, message);
    /// <summary>Nothing was done to the computer.</summary>
    public static ActionResult Failed(string message) => new(false, message);
}

/// <summary>What accessibility says is at a point. <see cref="Interactive"/> is false for plain panes and text.</summary>
public sealed record ElementInfo(string Role, string Name, bool Interactive, bool Editable, bool IsPassword, int Left, int Top, int Width, int Height)
{
    public bool Contains(int x, int y) => x >= Left && x < Left + Width && y >= Top && y < Top + Height;
}

/// <summary>Where an action will land, in physical pixels. <see cref="Refusal"/> is set when that window must not be driven.</summary>
public sealed record Target(int X, int Y, ElementInfo? Element, bool Snapped = false, string? Refusal = null);

public interface IScreen
{
    Frame Capture();
}

public interface IExecutor
{
    /// <summary>Looks up the element at a point, moving slightly to the only interactive element nearby when the point just misses it.</summary>
    Target Resolve(int x, int y);
    Target ResolveElement(ClickElementAction click, Frame frame) => new(0, 0, null, Refusal: "此執行器不支援元素點擊");
    /// <summary>The element with the keyboard focus, if it can be told.</summary>
    ElementInfo? Focused();
    /// <summary>A short listing of the foreground window with coordinates of <paramref name="frame"/>.</summary>
    string ListElements(Frame frame, int maxChars, string? query = null);
    Task<ActionResult> ExecuteAsync(AgentAction action, Target? target, CancellationToken ct);
}

public interface IApprovalGate
{
    /// <summary>Asks the user; the window that was in front is back in front when this returns.</summary>
    Task<bool> ApproveAsync(string description, string reason, CancellationToken ct);
    /// <summary>Asks whether a long task may take <paramref name="more"/> further steps. No answer counts as no.</summary>
    Task<bool> ContinueAsync(int steps, int more, CancellationToken ct);
}

public sealed class ScreenUnavailableException(string message, Exception? inner = null) : Exception(message, inner);
