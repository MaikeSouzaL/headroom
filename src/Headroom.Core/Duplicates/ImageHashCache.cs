using System.Collections.Concurrent;
using Headroom.Core.Settings;

namespace Headroom.Core.Duplicates;

/// <summary>Resultado guardado para um arquivo: hash (null = imagem lisa demais) e dimensões em pé.</summary>
internal readonly record struct CachedImage(long Size, long LastWriteTicks, ImageHash? Hash, int Width, int Height);

/// <summary>
/// Cache dos hashes por (caminho, tamanho, data de modificação) em %LOCALAPPDATA%\Headroom: numa segunda busca só
/// as fotos novas ou alteradas são decodificadas. Formato binário simples; arquivo ilegível ou de outra versão é
/// ignorado (recomeça vazio), nunca derruba a busca.
/// </summary>
internal sealed class ImageHashCache
{
    private const int Magic = 0x49535248; // "HRSI"
    private const int Version = 1;

    private readonly ConcurrentDictionary<string, CachedImage> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _used = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _usedGate = new();

    public ImageHashCache(string? filePath)
    {
        FilePath = filePath;
    }

    public string? FilePath { get; }

    public int Count => _entries.Count;

    public static string DefaultPath => AppPaths.SimilarImagesCacheFile;

    public void Load()
    {
        if (FilePath is null || !File.Exists(FilePath))
        {
            return;
        }

        try
        {
            using var reader = new BinaryReader(File.OpenRead(FilePath));
            if (reader.ReadInt32() != Magic || reader.ReadInt32() != Version)
            {
                return;
            }

            int count = reader.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                string path = reader.ReadString();
                long size = reader.ReadInt64();
                long ticks = reader.ReadInt64();
                int width = reader.ReadInt32();
                int height = reader.ReadInt32();
                ImageHash? hash = reader.ReadBoolean() ? new ImageHash(reader.ReadUInt64(), reader.ReadUInt64()) : null;
                _entries[path] = new CachedImage(size, ticks, hash, width, height);
            }
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or UnauthorizedAccessException
                                       or FormatException or ArgumentException)
        {
            _entries.Clear();
        }
    }

    public bool TryGet(string path, long size, long lastWriteTicks, out CachedImage entry)
    {
        if (_entries.TryGetValue(path, out entry) && entry.Size == size && entry.LastWriteTicks == lastWriteTicks)
        {
            lock (_usedGate)
            {
                _used.Add(path);
            }

            return true;
        }

        return false;
    }

    public void Set(string path, CachedImage entry)
    {
        _entries[path] = entry;
        lock (_usedGate)
        {
            _used.Add(path);
        }
    }

    /// <summary>Grava o cache. Entradas de arquivos que não foram vistos agora só ficam se o arquivo ainda existir.</summary>
    public void Save(CancellationToken cancellationToken = default)
    {
        if (FilePath is null)
        {
            return;
        }

        try
        {
            var keep = new List<KeyValuePair<string, CachedImage>>(_entries.Count);
            foreach (var pair in _entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool used;
                lock (_usedGate)
                {
                    used = _used.Contains(pair.Key);
                }

                if (used || File.Exists(pair.Key))
                {
                    keep.Add(pair);
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            string temp = FilePath + ".tmp";
            using (var writer = new BinaryWriter(File.Create(temp)))
            {
                writer.Write(Magic);
                writer.Write(Version);
                writer.Write(keep.Count);
                foreach (var (path, e) in keep)
                {
                    writer.Write(path);
                    writer.Write(e.Size);
                    writer.Write(e.LastWriteTicks);
                    writer.Write(e.Width);
                    writer.Write(e.Height);
                    writer.Write(e.Hash is not null);
                    if (e.Hash is { } hash)
                    {
                        writer.Write(hash.DHash);
                        writer.Write(hash.AHash);
                    }
                }
            }

            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cache é só otimização: se não der para gravar, a próxima busca apenas recalcula.
        }
    }
}
