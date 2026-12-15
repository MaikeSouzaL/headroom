namespace Headroom.Core.Cleanup;

/// <summary>
/// Estimativa grosseira do tempo da limpeza, para avisar antes de começar. Custos medidos num SSD NVMe com
/// Windows 10 (o que pesa é o número de pastas e arquivos, não o tamanho):
/// <list type="bullet">
/// <item>Lixeira do Windows (Shell): ~0,3 s por pasta mais ~0,4 ms por arquivo dentro dela; arquivo solto ~5 ms
/// (em lote). Mandar várias pastas numa chamada ou em paralelo não muda nada: o Windows faz uma por vez.</item>
/// <item>Exclusão definitiva do app: ~0,6 ms por arquivo (teste de uso e exclusão) e ~1 ms por pasta.</item>
/// </list>
/// </summary>
public static class CleanupTimeEstimate
{
    private const double RecycleFolderSeconds = 0.3;
    private const double RecycleFileInFolderSeconds = 0.0004;
    private const double RecycleLooseFileSeconds = 0.005;
    private const double PermanentFolderSeconds = 0.001;
    private const double PermanentFileSeconds = 0.0006;

    /// <summary>Tempo para mandar o item para a Lixeira.</summary>
    public static double RecycleSeconds(CleanupItem item) =>
        item.IsDirectory
            ? RecycleFolderSeconds + Math.Max(0, item.FileCount) * RecycleFileInFolderSeconds
            : RecycleLooseFileSeconds;

    /// <summary>Tempo para excluir o item de vez.</summary>
    public static double PermanentSeconds(CleanupItem item) =>
        item.IsDirectory
            ? PermanentFolderSeconds + Math.Max(0, item.FileCount) * PermanentFileSeconds
            : PermanentFileSeconds;

    /// <summary>
    /// Totais da limpeza: com o modo escolhido (<paramref name="useRecycleBin"/>; regras que sempre excluem de vez
    /// contam como exclusão) e tudo como exclusão definitiva.
    /// </summary>
    public static (TimeSpan Chosen, TimeSpan Permanent) Total(
        IEnumerable<(CleanupItem Item, bool AlwaysPermanent)> items, bool useRecycleBin)
    {
        double chosen = 0;
        double permanent = 0;
        foreach (var (item, alwaysPermanent) in items)
        {
            double p = PermanentSeconds(item);
            permanent += p;
            chosen += useRecycleBin && !alwaysPermanent ? RecycleSeconds(item) : p;
        }

        return (TimeSpan.FromSeconds(chosen), TimeSpan.FromSeconds(permanent));
    }
}
