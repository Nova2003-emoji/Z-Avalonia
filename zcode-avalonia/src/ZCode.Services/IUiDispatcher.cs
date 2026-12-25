namespace ZCode.Services;

/// <summary>
/// Marshals work onto the UI thread. Implemented by ZCode.App over Avalonia's Dispatcher;
/// ViewModels only ever see this interface, which keeps them testable without Avalonia.
/// </summary>
public interface IUiDispatcher
{
    bool IsUiThread { get; }

    /// <summary>Run now on the UI thread, otherwise queue it.</summary>
    void Post(Action action);
}

/// <summary>Test/synchronous dispatcher: executes inline on the calling thread.</summary>
public sealed class InlineUiDispatcher : IUiDispatcher
{
    public static readonly InlineUiDispatcher Instance = new();

    public bool IsUiThread => true;

    public void Post(Action action) => action();
}
