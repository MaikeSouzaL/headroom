namespace Headroom.Core.Security;

/// <summary>Opções da trituração de arquivos.</summary>
public sealed class ShredOptions
{
    /// <summary>Passagens de sobrescrita: 1 (dados aleatórios) ou 3 (zeros, uns e aleatórios).</summary>
    public int Passes { get; init; } = 1;

    /// <summary>Intervalo mínimo entre relatórios de progresso (padrão 100 ms).</summary>
    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromMilliseconds(100);
}

/// <summary>Andamento da trituração.</summary>
/// <param name="BytesDone">Bytes já sobrescritos (somando todas as passagens).</param>
/// <param name="BytesTotal">Bytes a sobrescrever no total (tamanho dos arquivos × passagens).</param>
/// <param name="FilesDone">Arquivos já processados (triturados ou pulados).</param>
/// <param name="FilesTotal">Arquivos a processar.</param>
/// <param name="CurrentPath">Arquivo em andamento.</param>
public sealed record ShredProgress(long BytesDone, long BytesTotal, int FilesDone, int FilesTotal, string CurrentPath)
{
    public double Fraction => BytesTotal <= 0 ? (FilesTotal <= 0 ? 0 : FilesDone / (double)FilesTotal) : Math.Min(1, BytesDone / (double)BytesTotal);
}

/// <summary>Resultado da trituração: o que foi destruído, o que foi pulado e por quê.</summary>
public sealed class ShredResult
{
    private const int MaxMessages = 300;
    private readonly List<string> _messages = new();

    public int FilesShredded { get; private set; }

    /// <summary>Tamanho dos arquivos triturados (não conta as passagens extras).</summary>
    public long BytesShredded { get; private set; }

    public int DirectoriesRemoved { get; private set; }

    /// <summary>Atalhos (links/junctions) removidos sem tocar no destino.</summary>
    public int LinksRemoved { get; private set; }

    public int SkippedInUse { get; private set; }
    public int SkippedProtected { get; private set; }
    public int SkippedHardLinks { get; private set; }
    public int SkippedAccessDenied { get; private set; }
    public int NotFound { get; private set; }
    public int Errors { get; private set; }
    public bool Cancelled { get; internal set; }

    public int TotalSkipped => SkippedInUse + SkippedProtected + SkippedHardLinks + SkippedAccessDenied;
    public IReadOnlyList<string> Messages => _messages;

    internal void AddShredded(long size) { FilesShredded++; BytesShredded += size; }
    internal void AddDirectory() => DirectoriesRemoved++;
    internal void AddLinkRemoved(string path) { LinksRemoved++; AddMessage($"Link/junction removido sem seguir: {path}"); }
    internal void AddInUse(string path) { SkippedInUse++; AddMessage($"Em uso: {path}"); }
    internal void AddProtected(string path, string reason) { SkippedProtected++; AddMessage($"Protegido: {path} ({reason})"); }
    internal void AddHardLink(string path) { SkippedHardLinks++; AddMessage($"Pulado (hardlink): {path} tem outros nomes no disco; sobrescrever destruiria os dados dos outros links."); }
    internal void AddDenied(string path) { SkippedAccessDenied++; AddMessage($"Sem permissão: {path}"); }
    internal void AddNotFound() => NotFound++;
    internal void AddError(string path, string message) { Errors++; AddMessage($"Erro em {path}: {message}"); }
    internal void AddInfo(string message) => AddMessage(message);

    private void AddMessage(string message)
    {
        if (_messages.Count < MaxMessages)
        {
            _messages.Add(message);
        }
    }
}

/// <summary>Padrão gravado ao limpar o espaço livre.</summary>
public enum WipePattern
{
    Zeros,
    Random,
}

/// <summary>Opções da limpeza de espaço livre.</summary>
public sealed class FreeSpaceWipeOptions
{
    /// <summary>Raiz do disco (ex.: "D:\"). Define de onde vem o espaço livre medido.</summary>
    public required string DriveRoot { get; init; }

    /// <summary>Onde criar a pasta temporária HeadroomWipe-* (padrão: a raiz do disco).</summary>
    public string? TargetFolder { get; init; }

    /// <summary>Espaço que nunca é consumido, para o Windows e outros programas não falharem (padrão 200 MB).</summary>
    public long ReserveBytes { get; init; } = FreeSpaceWiper.DefaultReserveBytes;

    /// <summary>Limite de bytes a gravar (null = até sobrar só a reserva). Os testes sempre usam um limite pequeno.</summary>
    public long? MaxBytes { get; init; }

    public WipePattern Pattern { get; init; } = WipePattern.Zeros;

    /// <summary>Tamanho máximo de cada arquivo de preenchimento.</summary>
    public long FileSizeBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>Intervalo mínimo entre relatórios de progresso (padrão 250 ms).</summary>
    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromMilliseconds(250);
}

/// <summary>Andamento da limpeza de espaço livre.</summary>
public sealed record FreeSpaceWipeProgress(long BytesWritten, long BytesToWrite, double BytesPerSecond, TimeSpan? Remaining)
{
    public double Fraction => BytesToWrite <= 0 ? 1 : Math.Min(1, BytesWritten / (double)BytesToWrite);
}

/// <summary>Resultado da limpeza de espaço livre.</summary>
public sealed class FreeSpaceWipeResult
{
    public long BytesWritten { get; internal set; }
    public int FilesCreated { get; internal set; }
    public bool Cancelled { get; internal set; }
    public TimeSpan Duration { get; internal set; }

    /// <summary>true se a pasta de preenchimento foi totalmente apagada.</summary>
    public bool CleanedUp { get; internal set; }

    /// <summary>Mensagem de erro, quando a limpeza parou por um problema.</summary>
    public string? Error { get; internal set; }
}
