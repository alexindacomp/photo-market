using Microsoft.UI.Dispatching;

namespace PhotoMarket.App;

/// <summary>
/// Keeps the program running after an unexpected error in code that runs from the window's queue: the rest of an async
/// event handler after await, a timer, an event from another thread. WinUI does not pass such errors to
/// Application.UnhandledException, it closes the program with 0xC000027B and leaves no trace of the cause.
/// </summary>
internal sealed class SafeContext(SynchronizationContext inner) : SynchronizationContext
{
    /// <summary>An error was caught and written to the log. Raised on the window's thread.</summary>
    public static event Action? ErrorCaught;

    public static void Install() => SetSynchronizationContext(new SafeContext(Current!));

    public static void Run(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
            try
            {
                ErrorCaught?.Invoke();
            }
            catch (Exception shown)
            {
                ErrorLog.Write(shown);
            }
        }
    }

    public override void Post(SendOrPostCallback d, object? state) => inner.Post(_ => Run(() => d(state)), null);

    public override void Send(SendOrPostCallback d, object? state) => inner.Send(d, state);

    public override SynchronizationContext CreateCopy() => this;
}

internal static class DispatcherQueueExtensions
{
    /// <summary>TryEnqueue that does not close the program when the action fails.</summary>
    public static void Post(this DispatcherQueue queue, Action action) => queue.TryEnqueue(() => SafeContext.Run(action));
}
