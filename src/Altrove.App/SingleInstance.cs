namespace Altrove.App;

/// <summary>
/// One Altrove per Windows session: with the window hidden in the notification area, opening Altrove again would
/// otherwise start a second copy. The second copy asks the first to show its window, then quits.
/// </summary>
internal static class SingleInstance
{
    private const string MutexName = @"Local\Altrove.App";
    private const string ShowEventName = @"Local\Altrove.App.Show";

    private static Mutex? _mutex;
    private static EventWaitHandle? _show;

    /// <summary>True for the first copy; a later one wakes the first and gets false.</summary>
    public static bool Claim()
    {
        _mutex = new Mutex(initiallyOwned: true, MutexName, out var first);
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        if (!first)
            _show.Set();
        return first;
    }

    /// <summary>Calls <paramref name="show"/> (on a background thread) each time another copy is started.</summary>
    public static void OnShowRequested(Action show)
    {
        if (_show is not { } signal)
            return;
        var thread = new Thread(() =>
        {
            while (signal.WaitOne())
                show();
        }) { IsBackground = true, Name = "Altrove single instance" };
        thread.Start();
    }
}
