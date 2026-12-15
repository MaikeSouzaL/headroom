using System.Text.Json;
using Headroom.Core.Settings;

namespace Headroom.Core.Optimization;

/// <summary>Registro de um serviço alterado: o tipo de inicialização que ele tinha antes da primeira alteração.</summary>
public sealed class ServiceOriginalRecord
{
    public ServiceStartType StartType { get; set; }
    public DateTime SavedAtUtc { get; set; }
}

/// <summary>
/// Pequeno JSON (%LOCALAPPDATA%\Headroom\servicos-originais.json) com o tipo de inicialização original dos serviços
/// que o Headroom alterou. Só grava na primeira alteração, para "Restaurar original" voltar ao estado de antes de tudo.
/// </summary>
public sealed class ServiceUndoStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _path;
    private readonly object _lock = new();

    public ServiceUndoStore(string? path = null)
    {
        _path = path ?? Path.Combine(AppPaths.DataDirectory, "servicos-originais.json");
    }

    public static string DefaultFile => Path.Combine(AppPaths.DataDirectory, "servicos-originais.json");

    public ServiceStartType? GetOriginal(string serviceName)
    {
        lock (_lock)
        {
            return Load().TryGetValue(serviceName, out var record) ? record.StartType : null;
        }
    }

    public IReadOnlyDictionary<string, ServiceStartType> GetAll()
    {
        lock (_lock)
        {
            return Load().ToDictionary(p => p.Key, p => p.Value.StartType, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Guarda o valor original se ainda não houver um. Devolve true se gravou agora.</summary>
    public bool SaveIfAbsent(string serviceName, ServiceStartType original)
    {
        lock (_lock)
        {
            var all = Load();
            if (all.ContainsKey(serviceName))
            {
                return false;
            }

            all[serviceName] = new ServiceOriginalRecord { StartType = original, SavedAtUtc = DateTime.UtcNow };
            Save(all);
            return true;
        }
    }

    public void Remove(string serviceName)
    {
        lock (_lock)
        {
            var all = Load();
            if (all.Remove(serviceName))
            {
                Save(all);
            }
        }
    }

    private Dictionary<string, ServiceOriginalRecord> Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, ServiceOriginalRecord>>(File.ReadAllText(_path));
                if (loaded is not null)
                {
                    return new Dictionary<string, ServiceOriginalRecord>(loaded, StringComparer.OrdinalIgnoreCase);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Arquivo ilegível: começa de novo (o pior caso é perder o "restaurar", nunca quebrar a tela).
        }

        return new Dictionary<string, ServiceOriginalRecord>(StringComparer.OrdinalIgnoreCase);
    }

    private void Save(Dictionary<string, ServiceOriginalRecord> all)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(all, JsonOptions));
        File.Move(temp, _path, overwrite: true);
    }
}
