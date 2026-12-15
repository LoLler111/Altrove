using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Altrove.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _model = new();
    private readonly TrayIcon _tray;
    private bool _closing;
    private bool _exiting;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _model;
        _tray = new TrayIcon(ShowFromTray, Exit);
        _model.UpdateRestartRequested += (_, _) => Exit();
        _model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.State) or nameof(MainViewModel.Status) or nameof(MainViewModel.TrayText))
                _tray.Text = _model.TrayText;
        };
        // Logging off or shutting down: really close. The window gets no Closing then, so the virtual monitor comes off now.
        Application.Current.SessionEnding += (_, _) =>
        {
            _exiting = true;
            _model.OnSessionEnding();
        };
        SingleInstance.OnShowRequested(() => Dispatcher.BeginInvoke(ShowFromTray));
        SourceInitialized += (_, _) => UseDarkTitleBar();
        // Hidden in the notification area or minimised: the receivers list can be looked for less often.
        IsVisibleChanged += (_, _) => _model.SetWindowShown(IsWindowShown);
        StateChanged += (_, _) => _model.SetWindowShown(IsWindowShown);
    }

    private bool IsWindowShown => IsVisible && WindowState != WindowState.Minimized;

    /// <summary>Back from the notification area (or Altrove opened again).</summary>
    private void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>The menu's «Esci», or an update that restarts the app: closes for real.</summary>
    private void Exit()
    {
        _exiting = true;
        Close();
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_closing)
            return;
        if (!_exiting)
        {
            // X only hides the window: the stream and the receivers list go on, from the notification area.
            e.Cancel = true;
            Hide();
            if (_model.TakeTrayHint())
                _tray.Notify("Altrove è ancora attivo", "È qui, vicino all'orologio. Per chiuderlo: tasto destro sull'icona → Esci.");
            return;
        }
        // Say goodbye to the receiver before the process goes away.
        e.Cancel = true;
        _closing = true;
        await _model.DisposeAsync();
        // DisposeAsync may finish at once, while this Closing is still running: close again only after it.
        _ = Dispatcher.BeginInvoke(Close);
    }

    protected override void OnClosed(EventArgs e)
    {
        _tray.Dispose();
        base.OnClosed(e);
    }

    private void UseDarkTitleBar()
    {
        const int immersiveDarkMode = 20;
        var enabled = 1;
        DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, immersiveDarkMode, ref enabled, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
