using System.Numerics;

namespace Headroom.Core.Duplicates;

/// <summary>
/// Índice de vizinhos por distância de Hamming (multi-index hashing): o hash de 64 bits é dividido em 4 pedaços de
/// 16 bits. Se dois hashes diferem em até T bits, algum pedaço difere em no máximo T/4 bits (princípio da casa dos
/// pombos). A consulta olha só os baldes dos pedaços a até T/4 bits de distância (697 baldes por pedaço para T=12)
/// em vez de comparar com todos os hashes, e o resultado é exato (nenhum vizinho é perdido).
/// Hashes sem estrutura (aleatórios) caem espalhados, então 50 mil imagens custam milhões, não bilhões, de comparações.
/// </summary>
internal sealed class HashIndex
{
    private const int Chunks = 4;
    private const int ChunkBits = 16;
    private const int Buckets = 1 << ChunkBits;
    private const int MaxSupportedDistance = 31;

    private static readonly Dictionary<int, ushort[]> MaskCache = new();

    private readonly ulong[] _hashes;
    private readonly int[][] _start = new int[Chunks][];
    private readonly int[][] _items = new int[Chunks][];
    private readonly int[] _stamp;
    private int _query;

    public HashIndex(ulong[] hashes)
    {
        _hashes = hashes;
        _stamp = new int[hashes.Length];
        for (int c = 0; c < Chunks; c++)
        {
            // Ordenação por contagem: start[b]..start[b+1] são os itens do balde b.
            var start = new int[Buckets + 1];
            foreach (ulong h in hashes)
            {
                start[Chunk(h, c) + 1]++;
            }

            for (int b = 0; b < Buckets; b++)
            {
                start[b + 1] += start[b];
            }

            var items = new int[hashes.Length];
            var fill = new int[Buckets];
            for (int i = 0; i < hashes.Length; i++)
            {
                int b = Chunk(hashes[i], c);
                items[start[b] + fill[b]++] = i;
            }

            _start[c] = start;
            _items[c] = items;
        }
    }

    private static int Chunk(ulong hash, int chunk) => (int)((hash >> (chunk * ChunkBits)) & 0xFFFF);

    /// <summary>Máscaras de 16 bits com até <paramref name="flips"/> bits ligados (as variações a visitar em cada pedaço).</summary>
    private static ushort[] MasksFor(int flips)
    {
        lock (MaskCache)
        {
            if (!MaskCache.TryGetValue(flips, out var masks))
            {
                var list = new List<ushort>();
                for (int v = 0; v < Buckets; v++)
                {
                    if (BitOperations.PopCount((uint)v) <= flips)
                    {
                        list.Add((ushort)v);
                    }
                }

                masks = list.ToArray();
                MaskCache[flips] = masks;
            }

            return masks;
        }
    }

    /// <summary>
    /// Adiciona a <paramref name="results"/> os índices cujo hash está a até <paramref name="maxDistance"/> bits de
    /// <paramref name="hash"/> e que passam em <paramref name="accept"/> (o próprio item não é filtrado aqui).
    /// Não é thread-safe: use uma instância por thread.
    /// </summary>
    public void Query(ulong hash, int maxDistance, List<int> results, Func<int, bool>? accept = null)
    {
        if (maxDistance is < 0 or > MaxSupportedDistance)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDistance), $"A distância precisa estar entre 0 e {MaxSupportedDistance}.");
        }

        int stamp = ++_query;
        var masks = MasksFor(maxDistance / Chunks);
        for (int c = 0; c < Chunks; c++)
        {
            int center = Chunk(hash, c);
            var start = _start[c];
            var items = _items[c];
            foreach (ushort mask in masks)
            {
                int bucket = center ^ mask;
                for (int k = start[bucket]; k < start[bucket + 1]; k++)
                {
                    int index = items[k];
                    if (_stamp[index] == stamp)
                    {
                        continue;
                    }

                    _stamp[index] = stamp;
                    if (BitOperations.PopCount(_hashes[index] ^ hash) <= maxDistance && (accept is null || accept(index)))
                    {
                        results.Add(index);
                    }
                }
            }
        }
    }
}
