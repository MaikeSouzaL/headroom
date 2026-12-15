namespace Headroom.Core.Optimization;

public enum ServiceStartType
{
    Automatic,
    AutomaticDelayed,
    Manual,
    Disabled,
}

public enum ServiceRunState
{
    Stopped,
    StartPending,
    StopPending,
    Running,
    ContinuePending,
    PausePending,
    Paused,
    Unknown,
}

/// <summary>Dados crus de um serviço, como o sistema informa (sem classificação).</summary>
public sealed class RawServiceInfo
{
    public required string Name { get; init; }
    public required string DisplayName { get; init; }
    public string? Description { get; init; }
    public ServiceRunState State { get; init; }
    public ServiceStartType StartType { get; init; }
    public string? ImagePath { get; init; }

    /// <summary>Parameters\ServiceDll (serviços que rodam dentro do svchost).</summary>
    public string? ServiceDll { get; init; }

    public string? Account { get; init; }
    public bool LaunchProtected { get; init; }
    public IReadOnlyList<string> DependsOn { get; init; } = [];
}

/// <summary>Serviço classificado e pronto para a tela.</summary>
public sealed class ServiceEntry
{
    public required RawServiceInfo Raw { get; init; }
    public string? ExecutablePath { get; init; }

    /// <summary>Grupo do svchost ("-k netsvcs"), quando o serviço roda dentro dele.</summary>
    public string? SvchostGroup { get; init; }

    /// <summary>Arquivo que realmente contém o serviço (ServiceDll no caso do svchost, senão o EXE).</summary>
    public string? BinaryPath { get; init; }

    public string? Company { get; init; }
    public required PublisherOrigin Origin { get; init; }
    public bool IsCritical { get; init; }
    public bool IsSecuritySoftware { get; init; }

    /// <summary>Nomes dos serviços que dependem deste e estão em execução.</summary>
    public IReadOnlyList<ServiceEntry> RunningDependents { get; set; } = [];

    public ServiceStartType? OriginalStartType { get; set; }

    public string Name => Raw.Name;
    public string DisplayName => Raw.DisplayName;
    public ServiceRunState State => Raw.State;
    public ServiceStartType StartType => Raw.StartType;

    public bool HasOriginalToRestore => OriginalStartType is { } original && original != StartType;

    /// <summary>Só serviços de terceiros, não críticos, podem ser alterados.</summary>
    public bool IsProtected => Origin != PublisherOrigin.ThirdParty || IsCritical;
}

public enum ServiceChangeOutcome
{
    Changed,
    NothingToDo,
    RequiresAdmin,
    Protected,
    NeedsConfirmation,
    NotFound,
    NoOriginalSaved,
    Failed,
}

public sealed record ServiceChangeResult(
    ServiceChangeOutcome Outcome,
    string? Message = null,
    IReadOnlyList<ServiceEntry>? Dependents = null)
{
    public bool Succeeded => Outcome is ServiceChangeOutcome.Changed or ServiceChangeOutcome.NothingToDo;
}

/// <summary>Acesso ao Gerenciador de Serviços do Windows (separado para os testes usarem um falso).</summary>
public interface IServiceBackend
{
    IReadOnlyList<RawServiceInfo> Enumerate();
    void SetStartType(string name, ServiceStartType startType);
    void Start(string name);
    void Stop(string name);
}
