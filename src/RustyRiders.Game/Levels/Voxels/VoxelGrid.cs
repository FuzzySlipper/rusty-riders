using Rusty.Engine;

namespace RustyRiders.Game.Levels.Voxels;

/// <summary>One populated 32x32x32 chunk ready to admit to a voxel <see cref="SpatialSession"/>.</summary>
internal readonly record struct VoxelChunkData(VoxelChunkIdentity Chunk, ushort[] Slots, uint[]? States);

/// <summary>
/// Sparse 32x32x32 voxel grid used off the Engine update thread to rasterize an entire level's architecture before
/// admitting non-empty chunks to the Engine. Cell indices follow Engine layout: X-fastest, then Y, then Z
/// (<c>x | (y &lt;&lt; 5) | (z &lt;&lt; 10)</c>). Cell state buffers are allocated lazily only for chunks carrying
/// non-zero variants (such as selective alcove murals).
/// </summary>
internal sealed class VoxelGrid
{
    internal const int Edge = 32;
    internal const int Mask = Edge - 1;
    internal const int Shift = 5;
    internal const int Volume = Edge * Edge * Edge;

    private readonly Dictionary<(int X, int Y, int Z), Chunk> chunks = [];

    internal void Set(int x, int y, int z, ushort slot)
    {
        (int cx, int cy, int cz) = (x >> Shift, y >> Shift, z >> Shift);
        int idx = (x & Mask) | ((y & Mask) << Shift) | ((z & Mask) << (Shift * 2));
        if (slot == 0)
        {
            if (chunks.TryGetValue((cx, cy, cz), out Chunk? existing))
            {
                existing.Slots[idx] = 0;
                if (existing.States is not null) existing.States[idx] = 0;
            }
            return;
        }
        Chunk chunk = GetOrCreate(cx, cy, cz);
        chunk.Slots[idx] = slot;
        if (chunk.States is not null) chunk.States[idx] = 0;
    }

    internal void SetWithState(int x, int y, int z, ushort slot, uint state)
    {
        (int cx, int cy, int cz) = (x >> Shift, y >> Shift, z >> Shift);
        int idx = (x & Mask) | ((y & Mask) << Shift) | ((z & Mask) << (Shift * 2));
        Chunk chunk = GetOrCreate(cx, cy, cz);
        chunk.Slots[idx] = slot;
        if (state != 0)
        {
            chunk.States ??= new uint[Volume];
            chunk.States[idx] = state;
        }
        else if (chunk.States is not null)
        {
            chunk.States[idx] = 0;
        }
    }

    internal ushort Get(int x, int y, int z)
    {
        if (!chunks.TryGetValue((x >> Shift, y >> Shift, z >> Shift), out Chunk? chunk)) return 0;
        return chunk.Slots[(x & Mask) | ((y & Mask) << Shift) | ((z & Mask) << (Shift * 2))];
    }

    /// <summary>Fills half-open box <c>[x0, x1) x [y0, y1) x [z0, z1)</c> chunk-by-chunk for fast rasterization.</summary>
    internal void FillBox(int x0, int y0, int z0, int x1, int y1, int z1, ushort slot, bool onlyIfEmpty = false)
    {
        if (x1 <= x0 || y1 <= y0 || z1 <= z0) return;
        int cx0 = x0 >> Shift, cx1 = (x1 - 1) >> Shift;
        int cy0 = y0 >> Shift, cy1 = (y1 - 1) >> Shift;
        int cz0 = z0 >> Shift, cz1 = (z1 - 1) >> Shift;

        for (int cz = cz0; cz <= cz1; cz++)
        {
            int lz0 = Math.Max(0, z0 - (cz << Shift));
            int lz1 = Math.Min(Edge, z1 - (cz << Shift));
            for (int cy = cy0; cy <= cy1; cy++)
            {
                int ly0 = Math.Max(0, y0 - (cy << Shift));
                int ly1 = Math.Min(Edge, y1 - (cy << Shift));
                for (int cx = cx0; cx <= cx1; cx++)
                {
                    int lx0 = Math.Max(0, x0 - (cx << Shift));
                    int lx1 = Math.Min(Edge, x1 - (cx << Shift));
                    if (slot == 0)
                    {
                        if (!chunks.TryGetValue((cx, cy, cz), out Chunk? existing)) continue;
                        ClearSlice(existing, lx0, lx1, ly0, ly1, lz0, lz1);
                        continue;
                    }
                    Chunk chunk = GetOrCreate(cx, cy, cz);
                    FillSlice(chunk, lx0, lx1, ly0, ly1, lz0, lz1, slot, onlyIfEmpty);
                }
            }
        }
    }

    internal void CarveBox(int x0, int y0, int z0, int x1, int y1, int z1) => FillBox(x0, y0, z0, x1, y1, z1, 0);

    /// <summary>Packs all non-empty chunks and returns them alongside total solid voxel count.</summary>
    internal (VoxelChunkData[] Chunks, long SolidVoxels) Export()
    {
        List<VoxelChunkData> result = new(chunks.Count);
        long solid = 0;
        foreach (((int cx, int cy, int cz), Chunk chunk) in chunks)
        {
            int count = 0;
            ushort[] slots = chunk.Slots;
            for (int i = 0; i < Volume; i++)
                if (slots[i] != 0) count++;
            if (count == 0) continue;
            solid += count;
            uint[]? states = chunk.States;
            if (states is not null && !states.AsSpan().ContainsAnyExcept(0u)) states = null;
            result.Add(new VoxelChunkData(new VoxelChunkIdentity(cx, cy, cz), slots, states));
        }
        return ([.. result], solid);
    }

    private Chunk GetOrCreate(int cx, int cy, int cz)
    {
        if (!chunks.TryGetValue((cx, cy, cz), out Chunk? chunk))
            chunks[(cx, cy, cz)] = chunk = new Chunk();
        return chunk;
    }

    private static void FillSlice(Chunk chunk, int lx0, int lx1, int ly0, int ly1, int lz0, int lz1, ushort slot, bool onlyIfEmpty)
    {
        ushort[] slots = chunk.Slots;
        uint[]? states = chunk.States;
        int spanX = lx1 - lx0;
        for (int lz = lz0; lz < lz1; lz++)
        {
            int zOff = lz << (Shift * 2);
            for (int ly = ly0; ly < ly1; ly++)
            {
                int row = zOff | (ly << Shift) | lx0;
                if (!onlyIfEmpty)
                {
                    slots.AsSpan(row, spanX).Fill(slot);
                    if (states is not null) states.AsSpan(row, spanX).Clear();
                }
                else
                {
                    for (int i = 0; i < spanX; i++)
                        if (slots[row + i] == 0) slots[row + i] = slot;
                }
            }
        }
    }

    private static void ClearSlice(Chunk chunk, int lx0, int lx1, int ly0, int ly1, int lz0, int lz1)
    {
        ushort[] slots = chunk.Slots;
        uint[]? states = chunk.States;
        int spanX = lx1 - lx0;
        for (int lz = lz0; lz < lz1; lz++)
        {
            int zOff = lz << (Shift * 2);
            for (int ly = ly0; ly < ly1; ly++)
            {
                int row = zOff | (ly << Shift) | lx0;
                slots.AsSpan(row, spanX).Clear();
                if (states is not null) states.AsSpan(row, spanX).Clear();
            }
        }
    }

    private sealed class Chunk
    {
        internal readonly ushort[] Slots = new ushort[Volume];
        internal uint[]? States;
    }
}
