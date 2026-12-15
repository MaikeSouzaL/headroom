using Headroom.App.Cli;
using Headroom.Core.Cli;

namespace Headroom.App;

/// <summary>
/// Ponto de entrada. Sem argumentos abre a interface; com argumentos de linha de comando
/// (ex.: --profile rapida --silent --log) executa sem janela principal.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var options = CommandLineOptions.Parse(args);
        if (options.IsCommandLineMode)
        {
            return CliRunner.Run(options);
        }

        // Monitor na bandeja já rodando em outro processo: só traz a janela dele para a frente
        // (--tray apenas confirma que ele existe; --window força uma janela nova, ex.: ao reiniciar como administrador).
        if (!options.ForceWindow && Services.TrayService.SignalRunningHost(showWindow: !options.Tray))
        {
            return 0;
        }

        var app = new App { StartInTray = options.Tray };
        app.InitializeComponent();
        return app.Run();
    }
}
