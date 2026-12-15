using Microsoft.Win32;

namespace Headroom.Core.Settings;

/// <summary>
/// Inicia o monitor na bandeja junto com o Windows (valor em HKCU\...\Run, só para o usuário atual).
/// Se o usuário desativar a entrada no Gerenciador de Tarefas, o Windows respeita isso (StartupApproved).
/// </summary>
public sealed class StartupRegistration
{
    public const string DefaultRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string DefaultValueName = "Headroom (monitor)";

    private readonly string _runKey;
    private readonly string _valueName;

    public StartupRegistration(string runKey = DefaultRunKey, string valueName = DefaultValueName)
    {
        _runKey = runKey;
        _valueName = valueName;
    }

    public static string CommandFor(string executable) => $"\"{executable}\" --tray";

    public string? CurrentCommand
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(_runKey);
            return key?.GetValue(_valueName) as string;
        }
    }

    public bool IsRegistered => CurrentCommand is not null;

    /// <summary>Grava (ou corrige, se o executável mudou de lugar) a entrada de inicialização.</summary>
    public void Register(string executable)
    {
        string command = CommandFor(executable);
        if (string.Equals(CurrentCommand, command, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        using var key = Registry.CurrentUser.CreateSubKey(_runKey, writable: true);
        key.SetValue(_valueName, command, RegistryValueKind.String);
    }

    public void Unregister()
    {
        using var key = Registry.CurrentUser.OpenSubKey(_runKey, writable: true);
        if (key?.GetValue(_valueName) is not null)
        {
            key.DeleteValue(_valueName, throwOnMissingValue: false);
        }
    }
}
