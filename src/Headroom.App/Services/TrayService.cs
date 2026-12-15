using System.Windows.Threading;
using Headroom.Core.Cleanup;
using Headroom.Core.Cleanup.Deletion;
using Headroom.Core.Drives;
using Headroom.Core.Formatting;
using Headroom.Core.History;
using Headroom.Core.Settings;

namespace Headroom.App.Services;

/// <summary>
/// Monitor na bandeja: ícone ao lado do relógio que vigia o espaço livre a cada 5 minutos, avisa quando um disco
/// fica abaixo do limite e (se ligado) roda a limpeza turbo sozinho. Só um processo hospeda o ícone: abrir o
/// Headroom de novo apenas traz a janela desse processo para a frente.
/// </summary>
public sealed class TrayService : IDisposable
{
    /// <summary>Evento nomeado que marca o processo que hospeda o ícone e pede para ele mostrar a janela.</summary>
    private const string ShowWindowSignalName = @"Local\Headroom.Bandeja.MostrarJanela";

    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(5);

    private readonly AppServices _services;
    private readonly Action _showWindow;
    private readonly Action _turboFromTray;
    private readonly Action _exit;
    private readonly LowSpaceMonitor _monitor = new();
    private readonly StartupRegistration _startup = new();
    private TrayIcon? _icon;
    private EventWaitHandle? _signal;
    private RegisteredWaitHandle? _signalWait;
    private DispatcherTimer? _timer;
    private IReadOnlyList<DriveSummary> _drives = Array.Empty<DriveSummary>();
    private bool _checking;
    private bool _toldAboutHiding;

    public TrayService(AppServices services, Action showWindow, Action turboFromTray, Action exit)
    {
        _services = services;
        _showWindow = showWindow;
        _turboFromTray = turboFromTray;
        _exit = exit;
    }

    public bool IsActive => _icon is not null;

    /// <summary>Se outro processo já hospeda o monitor, pede para ele mostrar a janela. Retorna true nesse caso.</summary>
    public static bool SignalRunningHost(bool showWindow)
    {
        if (!EventWaitHandle.TryOpenExisting(ShowWindowSignalName, out var signal))
        {
            return false;
        }

        using (signal)
        {
            if (showWindow)
            {
                signal.Set();
            }
        }

        return true;
    }

    /// <summary>Liga ou desliga o monitor conforme as configurações atuais.</summary>
    public void ApplySettings()
    {
        if (_services.Settings.TrayMonitorEnabled)
        {
            Start();
        }
        else
        {
            Stop();
            TryStartup(register: false);
        }
    }

    /// <summary>Cria o ícone. Retorna false se outro processo já hospeda o monitor.</summary>
    public bool Start()
    {
        TryStartup(register: true);
        if (IsActive)
        {
            return true;
        }

        var signal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowSignalName, out bool createdNew);
        if (!createdNew)
        {
            signal.Dispose();
            return false;
        }

        var dispatcher = Dispatcher.CurrentDispatcher;
        _signal = signal;
        _signalWait = ThreadPool.RegisterWaitForSingleObject(signal,
            (_, _) => dispatcher.BeginInvoke(_showWindow), null, Timeout.Infinite, executeOnlyOnce: false);

        _icon = new TrayIcon("Headroom — verificando o espaço livre…") { MenuBuilder = BuildMenu };
        _icon.Activated += (_, _) => _showWindow();

        // Primeira verificação logo depois de iniciar (sem pesar no logon), depois a cada 5 minutos.
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(15) };
        _timer.Tick += async (_, _) =>
        {
            _timer.Interval = CheckInterval;
            await CheckAsync(reportAlways: false);
        };
        _timer.Start();
        return true;
    }

    public void Stop()
    {
        _timer?.Stop();
        _timer = null;
        _signalWait?.Unregister(null);
        _signalWait = null;
        _signal?.Dispose();
        _signal = null;
        _icon?.Dispose();
        _icon = null;
    }

    /// <summary>Ao fechar a janela com o monitor ligado: avisa (uma vez) que o app continua na bandeja.</summary>
    public void NotifyHidden()
    {
        if (_toldAboutHiding || _icon is null)
        {
            return;
        }

        _toldAboutHiding = true;
        _icon.ShowBalloon("O Headroom continua na bandeja",
            "O monitor de espaço segue ligado. Clique no ícone para abrir; para encerrar, use Sair no menu do ícone.");
    }

    public void ShowBalloon(string title, string text, bool warning = false) => _icon?.ShowBalloon(title, text, warning);

    private IReadOnlyList<TrayMenuItem> BuildMenu()
    {
        var items = new List<TrayMenuItem>
        {
            new("Abrir o Headroom", _showWindow, IsDefault: true),
            TrayMenuItem.Separator,
        };

        foreach (var drive in _drives.Where(d => d.DriveType == DriveType.Fixed))
        {
            bool low = LowSpaceMonitor.IsLow(drive, _services.Settings.FreeSpaceAlertPercent);
            items.Add(new($"{drive.Letter}  {ByteSize.Format(drive.FreeBytes)} livres ({ByteSize.FormatPercent(drive.FreeFraction)})" +
                          (low ? "  ⚠" : string.Empty), IsEnabled: false));
        }

        items.Add(new("Verificar o espaço agora", () => _ = CheckAsync(reportAlways: true)));
        items.Add(TrayMenuItem.Separator);
        items.Add(new("Limpeza turbo agora…", _turboFromTray));
        items.Add(TrayMenuItem.Separator);
        items.Add(new("Sair do Headroom", _exit));
        return items;
    }

    private async Task CheckAsync(bool reportAlways)
    {
        if (_checking || _icon is null)
        {
            return;
        }

        _checking = true;
        try
        {
            _drives = await Task.Run(DriveService.GetDrives);
            if (_icon is null)
            {
                return;
            }

            _icon.Tooltip = LowSpaceMonitor.Tooltip(_drives);
            var settings = _services.Settings;
            var now = DateTime.Now;
            var check = _monitor.Check(_drives, settings.FreeSpaceAlertPercent, now);

            if (_monitor.ShouldAutoClean(check, settings.AutoCleanOnLowSpace, now) && !_services.TurboRunning)
            {
                _monitor.MarkAutoClean(now);
                await AutoCleanAsync(check);
                return;
            }

            if (check.ToAlert.Count > 0 && settings.FreeSpaceAlertEnabled)
            {
                _icon.ShowBalloon("Pouco espaço livre",
                    LowSpaceMonitor.Describe(check.ToAlert) + $"\nAbaixo de {settings.FreeSpaceAlertPercent:0}%. Clique para abrir o Headroom.",
                    warning: true);
            }
            else if (reportAlways)
            {
                _icon.ShowBalloon(check.Low.Count > 0 ? "Pouco espaço livre" : "Espaço livre",
                    LowSpaceMonitor.Describe(_drives.Where(d => d.DriveType == DriveType.Fixed)), warning: check.Low.Count > 0);
            }
        }
        catch (Exception ex)
        {
            App.LogCrash(ex);
        }
        finally
        {
            _checking = false;
        }
    }

    /// <summary>Limpeza turbo sem perguntar (opção ligada pelo usuário): exclui de vez, pois mandar para a Lixeira não libera espaço.</summary>
    private async Task AutoCleanAsync(LowSpaceCheck check)
    {
        _services.TurboRunning = true;
        try
        {
            var context = new Core.Cleanup.CleanupContext(_services.Settings, _services.IsAdministrator);
            var turbo = new TurboCleanup(context);
            var plan = await turbo.AnalyzeAsync(_services.CreateRuleCatalog().Rules);
            if (plan.IsEmpty)
            {
                _icon?.ShowBalloon("Pouco espaço livre",
                    LowSpaceMonitor.Describe(check.Low) +
                    "\nA limpeza automática não encontrou nada seguro para apagar. Abra o Headroom para ver o que ocupa o disco.",
                    warning: true);
                return;
            }

            var summary = await turbo.CleanAsync(plan, DeletionMode.Permanent, _services.IsAdministrator);
            _ = Task.Run(() => _services.History.AddCleanup(new CleanupHistoryEntry(DateTime.Now, summary.TotalBytesFreed,
                summary.BytesMovedToRecycleBin, summary.Results.Count, summary.TotalSkipped, summary.TotalErrors, summary.LogPath,
                "Automática (bandeja)")));
            _drives = await Task.Run(DriveService.GetDrives);
            if (_icon is not null)
            {
                _icon.Tooltip = LowSpaceMonitor.Tooltip(_drives);
                _icon.ShowBalloon("Limpeza automática concluída",
                    $"{ByteSize.Format(summary.TotalBytesFreed)} liberados (temporários e caches)." +
                    (summary.TotalSkipped > 0 ? $" {summary.TotalSkipped} item(ns) em uso foram pulados." : string.Empty) +
                    "\n" + LowSpaceMonitor.Describe(_drives.Where(d => d.IsSystemDrive)));
            }
        }
        finally
        {
            _services.TurboRunning = false;
        }
    }

    /// <summary>Grava ou remove a entrada "iniciar com o Windows" (falha aqui não impede o monitor).</summary>
    private void TryStartup(bool register)
    {
        try
        {
            if (register)
            {
                _startup.Register(AppPaths.ExecutablePath);
            }
            else
            {
                _startup.Unregister();
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            App.LogCrash(ex);
        }
    }

    public void Dispose() => Stop();
}
