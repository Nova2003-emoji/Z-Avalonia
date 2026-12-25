using Avalonia.Threading;
using ZCode.Services;

namespace ZCode.App.Platform;

/// <summary>Avalonia implementation of the ViewModel-side UI thread abstraction.</summary>
public sealed class AvaloniaUiDispatcher : IUiDispatcher
{
    public bool IsUiThread => Dispatcher.UIThread.CheckAccess();

    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }

        Dispatcher.UIThread.Post(action);
    }
}
