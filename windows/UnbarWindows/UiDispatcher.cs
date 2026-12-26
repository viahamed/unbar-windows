using System;
using System.Windows.Threading;

namespace UnbarWindows
{
    // Marshals an action to the UI thread and isolates failures:
    // a throwing subscriber must never poison the background
    // operation that raised it (a connect must not roll back
    // because a page repaint threw, and the 1 s poll must not
    // crash the app). A null dispatcher (before AppState is
    // initialized) runs the action inline.
    internal static class UiDispatcher
    {
        public static void Run(Dispatcher dispatcher, Action action)
        {
            if (action == null) return;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                try { action(); } catch (Exception) { }
            }
            else
            {
                try
                {
                    dispatcher.Invoke(() =>
                    {
                        try { action(); } catch (Exception) { }
                    });
                }
                catch (Exception) { /* dispatcher shutting down */ }
            }
        }

        public static void Raise(Dispatcher dispatcher, object sender, EventHandler handler)
        {
            if (handler == null) return;
            Run(dispatcher, () => handler(sender, EventArgs.Empty));
        }
    }
}
