using System.ServiceProcess;
using Altrove.Core.VirtualDisplay;
using Altrove.Service;

// Started by Windows (no arguments): the service. The rest is for Altrove (run as administrator) and for trying it by hand.
switch (args.FirstOrDefault())
{
    case "--install":
        return Setup.Install();
    case "--uninstall":
        return Setup.Uninstall();
    case "--console":
        // The same as the service, in this window, until Enter (as administrator, with the service stopped).
        using (var stop = new CancellationTokenSource())
        {
            Log.ToConsole = true;
            var running = new LeaseServer().RunAsync(stop.Token);
            Console.WriteLine("In ascolto: Invio per finire.");
            Console.ReadLine();
            stop.Cancel();
            await running;
        }
        return 0;
    case "--status":
        Console.WriteLine($"Servizio {DisplayServiceProtocol.ServiceName}, revisione {DisplayServiceProtocol.Revision}");
        Console.WriteLine($"Schermo virtuale: {VddDevice.Describe(VddDevice.Query())}");
        return 0;
    case null when !Environment.UserInteractive:
        ServiceBase.Run(new DisplayServiceHost());
        return 0;
    default:
        Console.WriteLine("""
            Servizio di Altrove per lo schermo virtuale: lo accende solo mentre Altrove trasmette in Estendi.
            Lo installa e lo aggiorna Altrove. Da amministratore:
              AltroveService --install     copia in Programmi\Altrove, registra e avvia il servizio
              AltroveService --uninstall   ferma e toglie il servizio (lo schermo virtuale resta spento)
              AltroveService --console     fa da servizio in questa finestra (con il servizio fermo)
              AltroveService --status      stato dello schermo virtuale
            """);
        return args.Length == 0 ? 0 : 2;
}

/// <summary>Windows' side of the service: start and stop. All the work is in <see cref="LeaseServer"/>.</summary>
internal sealed class DisplayServiceHost : ServiceBase
{
    private CancellationTokenSource? _stop;
    private Task? _running;

    public DisplayServiceHost()
    {
        ServiceName = DisplayServiceProtocol.ServiceName;
        CanStop = true;
        CanShutdown = true;
        AutoLog = false; // our own log; the event log would only say started and stopped
    }

    protected override void OnStart(string[] args)
    {
        _stop = new CancellationTokenSource();
        Log.Write($"Avviato (revisione {DisplayServiceProtocol.Revision}).");
        _running = Task.Run(async () =>
        {
            try
            {
                await new LeaseServer().RunAsync(_stop.Token);
            }
            catch (Exception ex)
            {
                // Ending the process lets Windows start the service again (its recovery actions); a stopped one would not.
                Log.Write($"Errore: {ex}");
                Environment.Exit(1);
            }
        });
    }

    protected override void OnStop() => Finish("Fermato.");

    // Windows shutting down: the device is left as it is, the next start turns it off.
    protected override void OnShutdown() => Finish("Windows si spegne.");

    private void Finish(string why)
    {
        Log.Write(why);
        _stop?.Cancel();
        try
        {
            _running?.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }
    }
}
