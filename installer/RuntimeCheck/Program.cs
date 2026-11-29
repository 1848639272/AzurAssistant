using System;
using System.Windows;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        var application = new Application();
        return application.Dispatcher.CheckAccess() ? 0 : 1;
    }
}
