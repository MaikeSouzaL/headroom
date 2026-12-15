using System.Runtime.InteropServices;
using System.Text;
using Headroom.Core.Formatting;
using Microsoft.Win32;

namespace Headroom.Core.Cleanup.Deletion;

/// <summary>
/// Quanto cabe na Lixeira de um disco. O Windows reserva um tamanho máximo por disco (Propriedades da Lixeira);
/// quando passa disso, ele apaga de vez os itens mais antigos da Lixeira para abrir espaço, e um item maior que o
/// limite inteiro é apagado de vez na hora, sem perguntar (as limpezas rodam sem diálogos).
/// </summary>
/// <param name="MaxBytes">Tamanho máximo configurado.</param>
/// <param name="UsedBytes">Quanto já está na Lixeira.</param>
/// <param name="Disabled">"Não mover arquivos para a Lixeira" está ligado: tudo é apagado de vez.</param>
public sealed record RecycleBinCapacity(long MaxBytes, long UsedBytes, bool Disabled)
{
    public long FreeBytes => Math.Max(0, MaxBytes - UsedBytes);

    private const string VolumesKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume";

    /// <summary>Lê a configuração da Lixeira do disco de <paramref name="root"/> (ex.: "C:\"); null se não der para saber.</summary>
    public static RecycleBinCapacity? For(string root)
    {
        try
        {
            var name = new StringBuilder(64);
            if (!GetVolumeNameForVolumeMountPointW(root, name, (uint)name.Capacity))
            {
                return null;
            }

            // "\\?\Volume{GUID}\" -> "{GUID}"
            string volume = name.ToString();
            int open = volume.IndexOf('{');
            int close = volume.IndexOf('}');
            if (open < 0 || close < open)
            {
                return null;
            }

            using var key = Registry.CurrentUser.OpenSubKey($@"{VolumesKey}\{volume[open..(close + 1)]}");
            if (key?.GetValue("MaxCapacity") is not int maxMegabytes)
            {
                return null;
            }

            bool disabled = key.GetValue("NukeOnDelete") is int nuke && nuke != 0;
            var info = new ShQueryRbInfo { cbSize = Marshal.SizeOf<ShQueryRbInfo>() };
            long used = SHQueryRecycleBinW(root, ref info) == 0 ? info.i64Size : 0;
            return new RecycleBinCapacity((long)(uint)maxMegabytes * 1024 * 1024, used, disabled);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or
                                       ArgumentException or ExternalException)
        {
            return null;
        }
    }

    /// <summary>
    /// Aviso para a confirmação da limpeza quando <paramref name="bytesToRecycle"/> não cabe no espaço livre da
    /// Lixeira de <paramref name="drive"/>; null quando cabe ou não se sabe o limite.
    /// </summary>
    public static string? Warning(string drive, long bytesToRecycle, RecycleBinCapacity? capacity)
    {
        if (capacity is null || bytesToRecycle <= 0)
        {
            return null;
        }

        if (capacity.Disabled)
        {
            return $"A Lixeira do {drive} está desativada no Windows: os {ByteSize.Format(bytesToRecycle)} deste disco " +
                   "serão apagados de vez, sem volta.";
        }

        if (bytesToRecycle <= capacity.FreeBytes)
        {
            return null;
        }

        return $"A Lixeira do {drive} guarda até {ByteSize.Format(capacity.MaxBytes)} " +
               $"({ByteSize.Format(capacity.FreeBytes)} livres) e {ByteSize.Format(bytesToRecycle)} vão para ela. " +
               "Para caber, o Windows apaga de vez os itens mais antigos da Lixeira (inclusive o que já estava lá) " +
               "e qualquer item maior que o limite: isso não poderá ser restaurado.";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShQueryRbInfo
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string rootPath, ref ShQueryRbInfo info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string volumeMountPoint, StringBuilder volumeName, uint bufferLength);
}
