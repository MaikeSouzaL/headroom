using System.ComponentModel;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using Microsoft.Win32;

namespace Headroom.Core.Optimization;

/// <summary>
/// Backend real: lê a configuração dos serviços no registro (HKLM\SYSTEM\CurrentControlSet\Services, leitura não
/// exige administrador) e o estado pelo ServiceController. Alterações vão pela API do Gerenciador de Serviços
/// (ChangeServiceConfig), que vale na hora — escrever direto no registro só teria efeito após reiniciar.
/// </summary>
public sealed class WindowsServiceBackend : IServiceBackend
{
    private const string ServicesKey = @"SYSTEM\CurrentControlSet\Services";

    public IReadOnlyList<RawServiceInfo> Enumerate()
    {
        var states = new Dictionary<string, ServiceRunState>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var service in ServiceController.GetServices())
            {
                using (service)
                {
                    states[service.ServiceName] = MapState(service.Status);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // Sem estado: as linhas aparecem como "desconhecido".
        }

        var result = new List<RawServiceInfo>();
        using var services = Registry.LocalMachine.OpenSubKey(ServicesKey);
        foreach (string name in services?.GetSubKeyNames() ?? [])
        {
            try
            {
                using var key = services!.OpenSubKey(name);
                if (key?.GetValue("Type") is not int type || (type & 0x30) == 0)
                {
                    continue; // driver (kernel/sistema de arquivos) ou chave que não é serviço Win32
                }

                int start = key.GetValue("Start") is int s ? s : 3;
                bool delayed = key.GetValue("DelayedAutostart") is int d && d == 1;

                string? serviceDll = null;
                using (var parameters = key.OpenSubKey("Parameters"))
                {
                    serviceDll = parameters?.GetValue("ServiceDll") as string;
                }

                serviceDll ??= key.GetValue("ServiceDll") as string;

                result.Add(new RawServiceInfo
                {
                    Name = name,
                    DisplayName = Resolve(key.GetValue("DisplayName") as string) ?? name,
                    Description = Resolve(key.GetValue("Description") as string),
                    State = states.TryGetValue(name, out var state) ? state : ServiceRunState.Unknown,
                    StartType = start switch
                    {
                        4 => ServiceStartType.Disabled,
                        3 => ServiceStartType.Manual,
                        _ => delayed && start == 2 ? ServiceStartType.AutomaticDelayed : ServiceStartType.Automatic,
                    },
                    ImagePath = key.GetValue("ImagePath") as string,
                    ServiceDll = serviceDll,
                    Account = key.GetValue("ObjectName") as string,
                    LaunchProtected = key.GetValue("LaunchProtected") is int lp && lp != 0,
                    DependsOn = (key.GetValue("DependOnService") as string[] ?? [])
                        .Where(n => !string.IsNullOrWhiteSpace(n) && !n.StartsWith('+')) // "+grupo" não é serviço
                        .ToArray(),
                });
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                // Chave ilegível: ignora este serviço.
            }
        }

        return result;
    }

    private static string? Resolve(string? text) => PublisherClassifier.ResolveIndirectString(text);

    private static ServiceRunState MapState(ServiceControllerStatus status) => status switch
    {
        ServiceControllerStatus.Stopped => ServiceRunState.Stopped,
        ServiceControllerStatus.StartPending => ServiceRunState.StartPending,
        ServiceControllerStatus.StopPending => ServiceRunState.StopPending,
        ServiceControllerStatus.Running => ServiceRunState.Running,
        ServiceControllerStatus.ContinuePending => ServiceRunState.ContinuePending,
        ServiceControllerStatus.PausePending => ServiceRunState.PausePending,
        ServiceControllerStatus.Paused => ServiceRunState.Paused,
        _ => ServiceRunState.Unknown,
    };

    public void Start(string name)
    {
        using var service = new ServiceController(name);
        if (service.Status == ServiceControllerStatus.Running)
        {
            return;
        }

        service.Start();
        service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
    }

    public void Stop(string name)
    {
        using var service = new ServiceController(name);
        if (service.Status == ServiceControllerStatus.Stopped)
        {
            return;
        }

        if (!service.CanStop)
        {
            throw new InvalidOperationException("O serviço não aceita ser parado.");
        }

        service.Stop();
        service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
    }

    public void SetStartType(string name, ServiceStartType startType)
    {
        IntPtr manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        try
        {
            IntPtr service = OpenServiceW(manager, name, ServiceChangeConfig);
            if (service == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            try
            {
                uint raw = startType switch
                {
                    ServiceStartType.Disabled => 4,
                    ServiceStartType.Manual => 3,
                    _ => 2,
                };

                if (!ChangeServiceConfigW(service, ServiceNoChange, raw, ServiceNoChange, null, null, IntPtr.Zero, null, null, null, null))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                if (raw == 2)
                {
                    var info = new DelayedAutoStartInfo { Delayed = startType == ServiceStartType.AutomaticDelayed ? 1 : 0 };
                    if (!ChangeServiceConfig2W(service, ServiceConfigDelayedAutoStartInfo, ref info))
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    }
                }
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceChangeConfig = 0x0002;
    private const uint ServiceNoChange = 0xFFFFFFFF;
    private const uint ServiceConfigDelayedAutoStartInfo = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct DelayedAutoStartInfo
    {
        public int Delayed;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr manager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfigW(IntPtr service, uint serviceType, uint startType, uint errorControl,
        string? binaryPath, string? loadOrderGroup, IntPtr tagId, string? dependencies, string? serviceStartName,
        string? password, string? displayName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "ChangeServiceConfig2W")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig2W(IntPtr service, uint infoLevel, ref DelayedAutoStartInfo info);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
