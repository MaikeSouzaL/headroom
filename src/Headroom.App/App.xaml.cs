using System.Globalization;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using Headroom.App.Services;
using Headroom.App.ViewModels;
using Headroom.App.Views;
using Headroom.Core.Settings;
using LiveChartsCore.SkiaSharpView;

namespace Headroom.App;

public partial class App : Application
{
    public static AppServices Services { get; private set; } = null!;

    /// <summary>Aberto com --tray (início com o Windows): só o ícone na bandeja, sem janela.</summary>
    public bool StartInTray { get; init; }

    /// <summary>
    /// Evento nomeado que o instalador e o desinstalador acionam para fechar o Headroom (inclusive o monitor na
    /// bandeja, que não tem janela) antes de trocar ou remover os arquivos.
    /// </summary>
    internal const string ExitSignalName = @"Local\Headroom.Sair";

    private TrayService _tray = null!;
    private EventWaitHandle? _exitSignal;
    private RegisteredWaitHandle? _exitWait;
    private MainWindow? _window;
    private MainViewModel? _mainViewModel;
    private bool _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var culture = CultureInfo.GetCultureInfo("pt-BR");
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        Thread.CurrentThread.CurrentCulture = culture;
        Thread.CurrentThread.CurrentUICulture = culture;
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(culture.IetfLanguageTag)));

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash(args.Exception);
            args.SetObserved();
        };

        Services = new AppServices();

        // Gráficos com fundo transparente: as cores de texto/eixos são definidas pelos ViewModels conforme o tema.
        LiveChartsCore.LiveCharts.Configure(config => config
            .AddSkiaSharp()
            .AddDefaultMappers()
            .AddDefaultTheme(theme => theme.VirtualBackroundColor = new LiveChartsCore.Drawing.LvcColor(0, 0, 0, 0)));

        // O app só termina por ExitApp: com o monitor ligado, fechar a janela apenas a esconde na bandeja.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        _tray = new TrayService(Services, ShowMainWindow, StartTurboFromTray, ExitApp);
        bool trayHosted = Services.Settings.TrayMonitorEnabled && _tray.Start();
        Services.SettingsChanged += (_, _) => _tray.ApplySettings();

        // Logoff, desligamento ou instalador fechando o app: sai de verdade, sem esconder a janela na bandeja.
        SessionEnding += (_, _) =>
        {
            _exiting = true;
            _tray.Dispose();
        };
        ListenForExitRequest();

        // Sobras de uma limpeza de espaço livre interrompida (pastas HeadroomWipe-* na raiz dos discos).
        _ = Task.Run(() =>
        {
            try
            {
                Core.Security.FreeSpaceWiper.CleanupLeftovers();
            }
            catch (Exception ex)
            {
                LogCrash(ex);
            }
        });

        if (StartInTray)
        {
            if (!trayHosted)
            {
                // Entrada de inicialização antiga com o monitor desligado: remove e sai sem abrir nada.
                if (!Services.Settings.TrayMonitorEnabled)
                {
                    _tray.ApplySettings();
                }

                ExitApp();
            }

            return;
        }

        ShowMainWindow();
        if (Services.Settings.TrayMonitorEnabled && !trayHosted)
        {
            RetryTrayLater();
        }
    }

    /// <summary>
    /// Reiniciado como administrador (--window): o processo antigo ainda segurava o monitor por alguns segundos.
    /// Tenta assumir o ícone depois que ele sair.
    /// </summary>
    private async void RetryTrayLater()
    {
        for (int attempt = 0; attempt < 5 && !_exiting; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            if (_exiting || !Services.Settings.TrayMonitorEnabled || _tray.IsActive || _tray.Start())
            {
                return;
            }
        }
    }

    /// <summary>Mostra a janela principal (criada na primeira vez; depois só volta da bandeja).</summary>
    private void ShowMainWindow()
    {
        if (_exiting)
        {
            return;
        }

        if (_window is null)
        {
            _mainViewModel = new MainViewModel(Services);
            _window = new MainWindow(_mainViewModel, Services);
            _window.Closing += OnMainWindowClosing;
            _window.Closed += (_, _) =>
            {
                _window = null;
                ExitApp();
            };
            MainWindow = _window;
            _window.Show();

            // Reabre as últimas análises salvas (sem escanear), se a opção estiver ligada.
            var vm = _mainViewModel;
            _window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(async () => await vm.OpenLastAnalysesOnStartAsync()));
            return;
        }

        if (!_window.IsVisible)
        {
            _window.Show();
        }

        if (_window.WindowState == WindowState.Minimized)
        {
            _window.WindowState = WindowState.Normal;
        }

        // Traz para a frente mesmo quando outra janela está ativa.
        _window.Activate();
        _window.Topmost = true;
        _window.Topmost = false;
        _window.Focus();
    }

    private void StartTurboFromTray()
    {
        ShowMainWindow();
        _mainViewModel?.StartTurboCleanup();
    }

    private void OnMainWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_exiting || !_tray.IsActive)
        {
            return;
        }

        // Monitor ligado: a janela vai para a bandeja (o que estiver rodando, como uma limpeza, continua).
        e.Cancel = true;
        _window!.Hide();
        _tray.NotifyHidden();
    }

    private void ListenForExitRequest()
    {
        try
        {
            _exitSignal = new EventWaitHandle(false, EventResetMode.ManualReset, ExitSignalName);
            var dispatcher = Dispatcher;
            _exitWait = ThreadPool.RegisterWaitForSingleObject(_exitSignal,
                (_, _) => dispatcher.BeginInvoke(ExitApp), null, Timeout.Infinite, executeOnlyOnce: true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException)
        {
            // Sem o evento, o instalador ainda fecha o app pelo Gerenciador de Reinicialização do Windows.
            _exitSignal?.Dispose();
            _exitSignal = null;
        }
    }

    /// <summary>Encerra o app de verdade (remove o ícone da bandeja antes).</summary>
    internal void ExitApp()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        _tray.Dispose();
        _window?.Close();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose(); // sem isso o ícone fica "fantasma" na bandeja até passar o mouse
        _exitWait?.Unregister(null);
        _exitSignal?.Dispose();
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash(e.Exception);
        e.Handled = true;
        MessageBox.Show(
            "Ocorreu um erro inesperado e a operação foi interrompida.\n\n" + DialogService.FriendlyMessage(e.Exception) +
            "\n\nOs detalhes foram gravados em " + AppPaths.LogsDirectory,
            "Headroom", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    internal static void LogCrash(Exception ex)
    {
        try
        {
            string dir = AppPaths.EnsureDirectory(AppPaths.LogsDirectory);
            File.AppendAllText(Path.Combine(dir, "erros.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
