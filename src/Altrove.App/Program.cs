using Velopack;

namespace Altrove.App;

public static class Program
{
    [STAThread]
    public static void Main()
    {
        // Must come first: when Setup.exe or the updater starts us with its hook arguments, this
        // handles them and exits. A downloaded update not applied yet is installed here too.
        // Uninstalling: the virtual display's service lives in Program Files, out of Velopack's reach; Windows asks the
        // user whether to remove it (Portable copies are never uninstalled: altrove-cli service-uninstall).
        VelopackApp.Build()
            .OnBeforeUninstallFastCallback(_ => Altrove.Capture.VirtualDisplay.VirtualDisplayService.StartUninstall())
            .Run();

        // The elevated helpers (driver installs) run next to the app on purpose.
        var helper = Environment.GetCommandLineArgs().Any(a => a is App.InstallVirtualDisplayArgument or App.InstallDisplayServiceArgument or App.InstallMicArgument);
        if (!helper && !SingleInstance.Claim())
            return; // the running copy shows its window

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
