using Velopack;

namespace Altrove.App;

public static class Program
{
    [STAThread]
    public static void Main()
    {
        // Must come first: when Setup.exe or the updater starts us with its hook arguments, this
        // handles them and exits. A downloaded update not applied yet is installed here too.
        VelopackApp.Build().Run();

        // The elevated helpers (driver installs) run next to the app on purpose.
        var helper = Environment.GetCommandLineArgs().Any(a => a is App.InstallVirtualDisplayArgument or App.InstallMicArgument);
        if (!helper && !SingleInstance.Claim())
            return; // the running copy shows its window

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
