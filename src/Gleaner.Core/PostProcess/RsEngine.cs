using Microsoft.Win32.SafeHandles;

namespace Gleaner.Core.PostProcess;

/// <summary>One input of a bulk Reed-Solomon computation: a slice-sized region of a file; bytes past ValidLength are zero.</summary>
internal readonly record struct RsInput(string Path, long Offset, long ValidLength);

/// <summary>Writes the coefficient of every output for input <paramref name="input"/> (span is zeroed beforehand).</summary>
internal delegate void RsCoefficients(int input, Span<ushort> coefficients);

/// <summary>Receives a finished chunk of an output slice. Called sequentially, per output in increasing offset order.</summary>
internal delegate void RsOutputSink(int output, long sliceOffset, ReadOnlySpan<byte> data);

/// <summary>Tuning knobs of <see cref="RsEngine"/> (tests use small budgets to force multi-pass processing).</summary>
internal sealed class RsOptions
{
    public static RsOptions Default { get; } = new();

    /// <summary>Approximate bytes used for slice buffers (outputs + double-buffered inputs).</summary>
    public long MemoryBudget { get; init; } = DefaultMemoryBudget();

    /// <summary>Inputs read per batch (each batch is applied to all outputs tile by tile).</summary>
    public int BatchSize { get; init; } = 16;

    /// <summary>Bytes per work item; a multiple of 64.</summary>
    public int TileSize { get; init; } = 16 * 1024;

    public int MaxDegreeOfParallelism { get; init; } = Environment.ProcessorCount;

    public Gf16Kernel Kernel { get; init; } = Gf16.BestKernel;

    private static long DefaultMemoryBudget()
    {
        long total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        long budget = total > 0 ? total / 8 : 256L << 20;
        return Math.Clamp(budget, 64L << 20, 1L << 30);
    }
}

/// <summary>
/// Computes outputs[k] = Σ_s coefficient(s, k) · input_s over GF(2^16) (16-bit little-endian words) for slice-sized
/// inputs streamed from files. Used both to create recovery slices and to reconstruct missing slices. Inputs are read
/// once per pass in batches (the next batch is read while the current one is processed); when all output slices do not
/// fit in the memory budget the slices are processed in several passes over byte ranges.
/// </summary>
internal static class RsEngine
{
    private const int MinChunk = 4096;
    private const int TableThreshold = 512;
    private const long TableArenaLimit = 32L << 20;
    private const long CoefficientCacheLimit = 16L << 20;

    public static async Task ComputeAsync(IReadOnlyList<RsInput> inputs, int outputCount, long sliceSize, RsCoefficients coefficients,
        RsOutputSink sink, RsOptions options, Action<double>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(coefficients);
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(options);
        if (outputCount <= 0) return;
        if (sliceSize <= 0 || (sliceSize & 3) != 0) throw new ArgumentOutOfRangeException(nameof(sliceSize));

        int m = outputCount;
        int batch = Math.Clamp(options.BatchSize, 1, Math.Max(1, inputs.Count));
        batch = (int)Math.Max(1, Math.Min(batch, TableArenaLimit / (2L * Gf16.TableBytes * m)));
        long perBuffer = options.MemoryBudget / (m + (2L * batch));
        long chunkLong = Math.Min(sliceSize, Math.Max(MinChunk, perBuffer & ~63L));
        int chunk = (int)Math.Min(chunkLong, 1 << 30);
        int passes = (int)((sliceSize + chunk - 1) / chunk);
        bool useTables = chunk >= TableThreshold;

        var outputs = new byte[m][];
        for (int k = 0; k < m; k++) outputs[k] = new byte[chunk];
        var sets = new[] { new BatchData(batch, chunk, m, useTables), new BatchData(batch, chunk, m, useTables) };
        int batches = (inputs.Count + batch - 1) / batch;
        double totalSteps = Math.Max(1.0, (double)passes * Math.Max(1, batches));
        long steps = 0;
        ushort[]? coefficientCache = passes > 1 && (long)inputs.Count * m <= CoefficientCacheLimit ? new ushort[inputs.Count * m] : null;
        bool[]? cached = coefficientCache is null ? null : new bool[inputs.Count];

        using var files = new HandleCache();
        Task? pending = null;
        try
        {
            for (int pass = 0; pass < passes; pass++)
            {
                long offset = (long)pass * chunk;
                int length = (int)Math.Min(chunk, sliceSize - offset);
                if (pass > 0)
                {
                    foreach (byte[] o in outputs) Array.Clear(o, 0, length);
                }

                if (batches > 0) pending = Task.Run(() => Load(0, sets[0], offset, length), ct);
                for (int b = 0; b < batches; b++)
                {
                    Task current = pending!;
                    pending = null;
                    await current.ConfigureAwait(false);
                    BatchData data = sets[b & 1];
                    if (b + 1 < batches)
                    {
                        int next = b + 1;
                        pending = Task.Run(() => Load(next, sets[next & 1], offset, length), ct);
                    }
                    Accumulate(data, outputs, length, m, options, ct);
                    progress?.Invoke(++steps / totalSteps);
                }

                ct.ThrowIfCancellationRequested();
                for (int k = 0; k < m; k++) sink(k, offset, outputs[k].AsSpan(0, length));
            }
        }
        finally
        {
            if (pending is not null)
            {
                try
                {
                    await pending.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Already failing; the original exception propagates.
                }
            }
        }

        void Load(int batchIndex, BatchData data, long offset, int length)
        {
            int start = batchIndex * batch;
            int count = Math.Min(batch, inputs.Count - start);
            data.Count = count;
            for (int s = 0; s < count; s++)
            {
                ct.ThrowIfCancellationRequested();
                RsInput input = inputs[start + s];
                Span<byte> buffer = data.Buffers[s].AsSpan(0, length);
                long readable = Math.Clamp(input.ValidLength - offset, 0, length);
                int got = readable > 0 ? files.Read(input.Path, buffer[..(int)readable], input.Offset + offset) : 0;
                buffer[got..].Clear();
            }

            void Prepare(int s)
            {
                int index = start + s;
                Span<ushort> coefs = data.Coefficients.AsSpan(s * m, m);
                if (cached is not null && cached[index])
                {
                    coefficientCache.AsSpan(index * m, m).CopyTo(coefs);
                }
                else
                {
                    coefs.Clear();
                    coefficients(index, coefs);
                    if (cached is not null)
                    {
                        coefs.CopyTo(coefficientCache.AsSpan(index * m, m));
                        cached[index] = true;
                    }
                }
                if (data.Tables is not null)
                {
                    for (int k = 0; k < m; k++)
                    {
                        if (coefs[k] > 1) Gf16.BuildTable(coefs[k], data.Tables.AsSpan(((s * m) + k) * Gf16.TableBytes, Gf16.TableBytes));
                    }
                }
            }

            if (count > 1 && (long)m * count >= 64)
            {
                Parallel.For(0, count, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, options.MaxDegreeOfParallelism) }, Prepare);
            }
            else
            {
                for (int s = 0; s < count; s++) Prepare(s);
            }
        }
    }

    private static void Accumulate(BatchData data, byte[][] outputs, int length, int m, RsOptions options, CancellationToken ct)
    {
        int count = data.Count;
        if (count == 0 || length == 0) return;
        int tile = Math.Max(64, options.TileSize & ~63);
        int tiles = (length + tile - 1) / tile;
        int dop = Math.Max(1, options.MaxDegreeOfParallelism);
        int kBlocks = Math.Clamp(((4 * dop) + tiles - 1) / tiles, 1, m);
        int perBlock = (m + kBlocks - 1) / kBlocks;
        kBlocks = (m + perBlock - 1) / perBlock;
        int items = tiles * kBlocks;
        ushort[] coefs = data.Coefficients;
        byte[]? tables = data.Tables;
        Gf16Kernel kernel = options.Kernel;

        void Work(int item)
        {
            int t = item % tiles;
            int kb = item / tiles;
            int off = t * tile;
            int len = Math.Min(tile, length - off);
            int k1 = Math.Min(m, (kb + 1) * perBlock);
            for (int k = kb * perBlock; k < k1; k++)
            {
                Span<byte> dst = outputs[k].AsSpan(off, len);
                for (int s = 0; s < count; s++)
                {
                    ushort c = coefs[(s * m) + k];
                    if (c == 0) continue;
                    ReadOnlySpan<byte> src = data.Buffers[s].AsSpan(off, len);
                    if (c == 1) Gf16.Xor(dst, src);
                    else if (tables is not null) Gf16.MulAdd(dst, src, tables.AsSpan(((s * m) + k) * Gf16.TableBytes, Gf16.TableBytes), kernel);
                    else Gf16.MulAddDirect(dst, src, c);
                }
            }
        }

        if (items == 1 || dop == 1 || (long)length * count * m < (1L << 20))
        {
            for (int i = 0; i < items; i++) Work(i);
        }
        else
        {
            Parallel.For(0, items, new ParallelOptions { MaxDegreeOfParallelism = dop, CancellationToken = ct }, Work);
        }
    }

    private sealed class BatchData
    {
        public BatchData(int batch, int chunk, int outputs, bool tables)
        {
            Buffers = new byte[batch][];
            for (int i = 0; i < batch; i++) Buffers[i] = new byte[chunk];
            Coefficients = new ushort[batch * outputs];
            Tables = tables ? new byte[batch * outputs * Gf16.TableBytes] : null;
        }

        public byte[][] Buffers { get; }
        public ushort[] Coefficients { get; }
        public byte[]? Tables { get; }
        public int Count { get; set; }
    }

    /// <summary>Read-only handles opened on demand and shared by all reads of one computation.</summary>
    private sealed class HandleCache : IDisposable
    {
        private readonly Dictionary<string, SafeFileHandle> _handles = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _lock = new();

        public int Read(string path, Span<byte> buffer, long offset)
        {
            SafeFileHandle? handle;
            lock (_lock)
            {
                if (!_handles.TryGetValue(path, out handle))
                {
                    handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    _handles[path] = handle;
                }
            }
            return FileHashing.ReadFully(handle, buffer, offset);
        }

        public void Dispose()
        {
            lock (_lock)
            {
                foreach (SafeFileHandle h in _handles.Values) h.Dispose();
                _handles.Clear();
            }
        }
    }
}
