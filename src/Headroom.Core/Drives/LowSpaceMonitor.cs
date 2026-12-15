using Headroom.Core.Formatting;

namespace Headroom.Core.Drives;

/// <summary>Resultado de uma verificação: discos abaixo do limite e quais deles devem ser avisados agora.</summary>
public sealed record LowSpaceCheck(IReadOnlyList<DriveSummary> Low, IReadOnlyList<DriveSummary> ToAlert);

/// <summary>
/// Regras do monitor na bandeja: avisa uma vez quando um disco fica abaixo do limite (e de novo só depois de
/// algumas horas, ou se ele se recuperar e voltar a cair) e decide quando a limpeza automática pode rodar.
/// </summary>
public sealed class LowSpaceMonitor
{
    private readonly Dictionary<string, DateTime> _alertedAt = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Repete o aviso de um disco que continua cheio depois deste intervalo.</summary>
    public TimeSpan RepeatAlertAfter { get; init; } = TimeSpan.FromHours(6);

    /// <summary>A limpeza automática roda no máximo uma vez neste intervalo.</summary>
    public TimeSpan AutoCleanInterval { get; init; } = TimeSpan.FromHours(24);

    public DateTime? LastAutoClean { get; private set; }

    public static bool IsLow(DriveSummary drive, double thresholdPercent) =>
        drive.DriveType == DriveType.Fixed && drive.TotalBytes > 0 && drive.FreeFraction * 100 < thresholdPercent;

    public LowSpaceCheck Check(IEnumerable<DriveSummary> drives, double thresholdPercent, DateTime now)
    {
        var low = drives.Where(d => IsLow(d, thresholdPercent)).ToList();

        // Disco que voltou a ter espaço: esquece o aviso para avisar de novo se ele encher outra vez.
        foreach (string recovered in _alertedAt.Keys.Except(low.Select(d => d.Letter), StringComparer.OrdinalIgnoreCase).ToList())
        {
            _alertedAt.Remove(recovered);
        }

        var toAlert = low.Where(d => !_alertedAt.TryGetValue(d.Letter, out var at) || now - at >= RepeatAlertAfter).ToList();
        foreach (var drive in toAlert)
        {
            _alertedAt[drive.Letter] = now;
        }

        return new LowSpaceCheck(low, toAlert);
    }

    /// <summary>
    /// A limpeza automática só ajuda o disco do sistema (temporários e caches ficam nele), então só roda
    /// quando ele está abaixo do limite, e no máximo uma vez por <see cref="AutoCleanInterval"/>.
    /// </summary>
    public bool ShouldAutoClean(LowSpaceCheck check, bool enabled, DateTime now) =>
        enabled && check.Low.Any(d => d.IsSystemDrive) && (LastAutoClean is null || now - LastAutoClean >= AutoCleanInterval);

    public void MarkAutoClean(DateTime now) => LastAutoClean = now;

    /// <summary>Texto do ícone da bandeja: "Headroom · C: 45 GB livres · D: 120 GB livres" (o Windows corta em 127).</summary>
    public static string Tooltip(IEnumerable<DriveSummary> drives)
    {
        string text = "Headroom";
        foreach (var drive in drives.Where(d => d.DriveType == DriveType.Fixed))
        {
            string part = $"\n{drive.Letter} {ByteSize.Format(drive.FreeBytes)} livres ({ByteSize.FormatPercent(drive.FreeFraction)})";
            if (text.Length + part.Length > 127)
            {
                break;
            }

            text += part;
        }

        return text;
    }

    /// <summary>"C: 12 GB livres (4%)" de cada disco, uma linha por disco.</summary>
    public static string Describe(IEnumerable<DriveSummary> drives) =>
        string.Join("\n", drives.Select(d => $"{d.Letter} {ByteSize.Format(d.FreeBytes)} livres ({ByteSize.FormatPercent(d.FreeFraction)})"));
}
