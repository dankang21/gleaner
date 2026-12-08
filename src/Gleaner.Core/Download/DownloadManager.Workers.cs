using System.Net.Sockets;
using Gleaner.Core.Common;
using Gleaner.Core.Decoding;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using BodyBuffer = Gleaner.Core.Nntp.PooledBufferWriter;
using DataBuffer = Gleaner.Core.Decoding.PooledBufferWriter;

namespace Gleaner.Core.Download;

// Worker loops: one per connection slot of every enabled server.
public sealed partial class DownloadManager
{
    private const int InitialBufferSize = 1024 * 1024;
    /// <summary>Buffers that grew beyond this for a huge article are given back after use.</summary>
    private const int MaxRetainedBuffer = 16 * 1024 * 1024;

    /// <summary>Per-worker buffers for the raw body and the decoded data, reused for every segment.</summary>
    private sealed class WorkerBuffers : IDisposable
    {
        public BodyBuffer Body { get; private set; } = new(InitialBufferSize);

        public DataBuffer Data { get; private set; } = new(InitialBufferSize);

        public void Trim()
        {
            if (Body.WrittenCount > MaxRetainedBuffer)
            {
                Body.Dispose();
                Body = new BodyBuffer(InitialBufferSize);
            }
            if (Data.WrittenCount > MaxRetainedBuffer)
            {
                Data.Dispose();
                Data = new DataBuffer(InitialBufferSize);
            }
            Body.Clear();
            Data.Clear();
        }

        public void Dispose()
        {
            Body.Dispose();
            Data.Dispose();
        }
    }

    private async Task WorkerLoopAsync(ServerSlot slot, WorkerHandle handle)
    {
        var stop = handle.Cts.Token;
        using var buffers = new WorkerBuffers();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    if (!await WorkOnceAsync(slot, stop, buffers).ConfigureAwait(false)) break;
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Never let a worker die: log, rest, continue.
                    _log.Error(LogSource, $"Download worker of {slot.Name} failed", ex);
                    try
                    {
                        await BackOffAsync(slot, stop).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }
        finally
        {
            // Unregisters from the run's token (StopWorkersLocked tolerates a disposed source).
            handle.Cts.Dispose();
        }
    }

    /// <summary>One round: wait for work, take a connection, pick a segment, process it. False when the worker should end.</summary>
    /// <remarks>
    /// While the server's login is rejected its workers take nothing; when the pause is over, one of them tries to log in
    /// again (only when something is waiting to be downloaded) and the others wait for the result.
    /// </remarks>
    private async Task<bool> WorkOnceAsync(ServerSlot slot, CancellationToken stop, WorkerBuffers buffers)
    {
        Task signal;
        NntpConnectionPool? pool;
        long restTicks = 0;
        bool hasWork = false;
        bool probe = false;
        int authEpoch;
        lock (_lock)
        {
            if (!_running || !slot.Active) return false;
            signal = _workSignal.Task;
            pool = slot.Pool;
            authEpoch = slot.AuthEpoch;
            if (slot.AuthBlocked)
            {
                long now = MonotonicClock.Now();
                if (slot.AuthProbing) restTicks = Math.Max(1, Tuning.AuthPause.Ticks); // a login result wakes them earlier
                else if (slot.AuthPausedUntil > now) restTicks = slot.AuthPausedUntil - now;
                else if (pool is not null && CanAssignLocked() && HasPendingWorkLocked()) probe = slot.AuthProbing = true;
            }
            else if (pool is not null && CanAssignLocked())
            {
                hasWork = FindWorkLocked(slot, take: false) is not null;
            }
        }

        if (restTicks > 0)
        {
            // Rest after a rejected login; new settings (ApplySettings signals) end the rest early.
            await WaitForSignalAsync(signal, TimeSpan.FromTicks(restTicks), stop).ConfigureAwait(false);
            return true;
        }
        if (!hasWork && !probe)
        {
            await signal.WaitAsync(stop).ConfigureAwait(false);
            return true;
        }

        NntpLease lease;
        bool probeEnded = !probe;
        try
        {
            if (MonotonicClock.Now() - Volatile.Read(ref _lastDiskCheck) > Tuning.DiskCheckMaxAge.Ticks)
            {
                CheckDiskSpace();
                lock (_lock)
                {
                    if (!CanAssignLocked()) return true;
                }
            }

            await _limiter.WaitAsync(stop).ConfigureAwait(false);

            try
            {
                lease = await pool!.AcquireAsync(priority: false, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                // The pool was disposed (server removed or settings changed): get the current one.
                RefreshPool(slot);
                await BackOffAsync(slot, stop).ConfigureAwait(false);
                return true;
            }
            catch (NntpAuthenticationException ex)
            {
                probeEnded = true;
                OnAuthenticationFailed(slot, ex, authEpoch, probe);
                return true;
            }
            catch (Exception ex) when (IsTransient(ex))
            {
                LogTransientFailure(slot, $"Cannot get a connection to {slot.Name}: {ex.Message}");
                await BackOffAsync(slot, stop).ConfigureAwait(false);
                return true;
            }
            if (probe)
            {
                probeEnded = true;
                OnLoginAccepted(slot, authEpoch);
            }
        }
        finally
        {
            if (!probeEnded)
            {
                lock (_lock) slot.AuthProbing = false;
            }
        }

        SegmentWork? work = null;
        lock (_lock)
        {
            if (!stop.IsCancellationRequested && slot.Active && CanAssignLocked() && FindWorkLocked(slot, take: true) is { } found)
            {
                work = TakeLocked(found, slot);
            }
        }
        if (work is null)
        {
            lease.Dispose(); // nothing left for this server: never hold a connection without work
            return true;
        }

        bool backOff = await ProcessSegmentAsync(work, lease, buffers).ConfigureAwait(false);
        if (backOff) await BackOffAsync(slot, stop).ConfigureAwait(false);
        return true;
    }

    /// <summary>Fetches, decodes and stores one segment. Returns true when the worker should back off (transient error).</summary>
    private async Task<bool> ProcessSegmentAsync(SegmentWork work, NntpLease lease, WorkerBuffers buffers)
    {
        var slot = work.Server;
        SegmentOutcome outcome;
        DoneInfo info = default;
        bool backOff = false;
        bool leaseReturned = false;
        try
        {
            buffers.Trim();
            int bytes;
            Interlocked.Increment(ref _activeRequests);
            try
            {
                var client = lease.Client;
                int previousLimit = client.MaxArticleBytes;
                client.MaxArticleBytes = Math.Max(1, Tuning.MaxArticleBytes);
                try
                {
                    bytes = await client.BodyAsync(work.Segment.MessageId, buffers.Body, work.Token).ConfigureAwait(false);
                }
                finally
                {
                    client.MaxArticleBytes = previousLimit;
                }
            }
            finally
            {
                Interlocked.Decrement(ref _activeRequests);
            }

            // The connection can serve others while this worker decodes and writes.
            lease.Dispose();
            leaseReturned = true;
            Volatile.Write(ref slot.FailureStreak, 0);
            _limiter.Charge(bytes);
            _meter.Add(bytes);
            (outcome, info) = StoreBody(work, buffers);
        }
        catch (NntpArticleNotFoundException)
        {
            Volatile.Write(ref slot.FailureStreak, 0); // a normal answer: the connection is fine
            outcome = SegmentOutcome.NotFound;
        }
        catch (OperationCanceledException) when (work.Token.IsCancellationRequested)
        {
            lease.MarkBroken(); // the response was cut off
            outcome = SegmentOutcome.Requeue;
        }
        catch (NntpAuthenticationException ex)
        {
            lease.MarkBroken();
            OnAuthenticationFailed(slot, ex, work.AuthEpoch, probe: false);
            outcome = SegmentOutcome.Requeue;
        }
        catch (Exception ex) when (IsTransient(ex))
        {
            lease.MarkBroken();
            LogTransientFailure(slot, $"{slot.Name}: segment {work.Segment.Number} of \"{FileNameOf(work.File)}\" failed: {ex.Message}");
            outcome = SegmentOutcome.Transient;
            backOff = true;
        }
        catch (Exception ex)
        {
            lease.MarkBroken();
            _log.Error(LogSource, $"{slot.Name}: unexpected error on segment {work.Segment.Number} of \"{FileNameOf(work.File)}\"", ex);
            outcome = SegmentOutcome.Transient;
            backOff = true;
        }
        finally
        {
            if (!leaseReturned) lease.Dispose();
        }

        lock (_lock) CompleteSegmentLocked(work, outcome, info);
        KickBackgroundWork();
        NotifyChanged();
        return backOff;
    }

    /// <summary>Decodes the body in the worker's buffer and writes the data. Runs outside the lock.</summary>
    private (SegmentOutcome Outcome, DoneInfo Info) StoreBody(SegmentWork work, WorkerBuffers buffers)
    {
        var data = buffers.Data;
        var body = buffers.Body.WrittenSpan;
        var part = BodyDecoder.Decode(body, data, work.AllowHeaderlessUU);
        if (part is null && work.Index > 0)
        {
            FirstPartKind kind;
            lock (_lock) kind = work.File.FirstKind;
            if (kind == FirstPartKind.UU && !work.AllowHeaderlessUU)
            {
                // The first segment turned out to be UU after this one was handed out.
                data.Clear();
                part = BodyDecoder.Decode(body, data, allowHeaderlessUU: true);
            }
            else if (kind == FirstPartKind.Unknown)
            {
                return (SegmentOutcome.Deferred, default);
            }
        }
        if (part is null) return (SegmentOutcome.NotFound, default); // nothing decodable: as if the server lacked it

        bool damaged = part.CrcMismatch || part.SizeMismatch
            || (part.Encoding == BodyEncoding.YEnc && !part.HasTrailer && part.DeclaredSize < 0);
        if (damaged)
        {
            // A part compared with a file finished before the app ended (nothing is written, see WritePart) tells nothing
            // about that file when its copy is damaged: as if the server lacked it (another server may have a good one).
            bool comparing;
            lock (work.File.IoGate) comparing = work.File.InPlacePending is not null;
            if (comparing) return (SegmentOutcome.NotFound, default);
        }
        // A damaged copy is stored anyway: when no other server has a better one, it is better than nothing.
        bool otherCandidate = damaged && HasOtherCandidate(work);

        int segmentCount;
        lock (_lock) segmentCount = work.File.Segments.Count;
        string? name = null;
        if (!string.IsNullOrWhiteSpace(part.FileName))
        {
            string clean = FileNames.Sanitize(part.FileName, "");
            if (clean.Length > 0) name = clean;
        }
        uint? fileCrc = part.FileCrc;
        if (fileCrc is null && part.Encoding == BodyEncoding.YEnc && part.Part == 0 && segmentCount == 1) fileCrc = part.ExpectedCrc;

        Placement placement;
        try
        {
            placement = WritePart(work, part, data.WrittenSpan, segmentCount);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PauseForWriteError(work.Job.Job.Folder, ex);
            return (SegmentOutcome.Requeue, default);
        }
        if (!placement.Placed)
        {
            // The part does not fit the file (wrong offset or size): another server may have a proper copy.
            return (HasOtherCandidate(work) ? SegmentOutcome.Corrupt : SegmentOutcome.Failed, default);
        }
        // A part cut to its declared range records what was written.
        uint crc = placement.Length == part.DataLength ? part.ComputedCrc : Crc32.Compute(data.WrittenSpan[..placement.Length]);
        var info = new DoneInfo(placement.Offset, placement.Length, crc, name, part.FileSize, fileCrc, part.Encoding, damaged, part.Total);
        return (otherCandidate ? SegmentOutcome.Corrupt : SegmentOutcome.Done, info);
    }

    private bool HasOtherCandidate(SegmentWork work)
    {
        lock (_lock) return HasOtherCandidateLocked(work.Segment, work.Server);
    }

    private static bool IsTransient(Exception ex) =>
        ex is NntpServiceUnavailableException or NntpConnectionException or NntpProtocolException or IOException
            or SocketException or TimeoutException;

    /// <summary>
    /// A login was rejected: the server takes no segments (other servers stand in; segments only a primary server could
    /// provide wait for it) and one worker tries again after a pause that doubles with every rejected try (at most
    /// <see cref="DownloadTuning.MaxAuthPause"/>). The connections of one attempt count once; results of a login with
    /// credentials that have changed since are ignored.
    /// </summary>
    private void OnAuthenticationFailed(ServerSlot slot, NntpAuthenticationException ex, int epoch, bool probe)
    {
        bool log;
        TimeSpan pause;
        lock (_lock)
        {
            if (probe) slot.AuthProbing = false;
            if (!slot.Active || slot.AuthEpoch != epoch || (slot.AuthBlocked && !probe)) return;
            slot.AuthFailures = Math.Min(slot.AuthFailures + 1, 30);
            pause = AuthPauseFor(slot.AuthFailures);
            slot.AuthPausedUntil = MonotonicClock.Now() + pause.Ticks;
            log = !slot.AuthErrorLogged;
            slot.AuthErrorLogged = true;
            if (!slot.AuthBlocked)
            {
                slot.AuthBlocked = true;
                UpdateServerLevelsLocked();
                RebuildRoutingLocked();
                SignalWorkLocked();
            }
        }
        if (log)
        {
            _log.Error(LogSource,
                $"Login to {slot.Name} was rejected ({ex.Message}); check the user name and password. Its downloads wait and other servers stand in; it is tried again in {Describe(pause)}.");
        }
        else
        {
            _log.Debug(LogSource, $"Login to {slot.Name} was rejected again ({ex.Message}); next try in {Describe(pause)}.");
        }
        KickBackgroundWork();
        NotifyChanged();
    }

    /// <summary>A login after a rejected one worked: the server takes segments again.</summary>
    private void OnLoginAccepted(ServerSlot slot, int epoch)
    {
        lock (_lock)
        {
            slot.AuthProbing = false;
            if (!slot.AuthBlocked || slot.AuthEpoch != epoch) return;
            slot.AuthBlocked = false;
            slot.AuthFailures = 0;
            slot.AuthPausedUntil = 0;
            slot.AuthErrorLogged = false;
            UpdateServerLevelsLocked();
            RebuildRoutingLocked();
            SignalWorkLocked();
        }
        _log.Info(LogSource, $"Login to {slot.Name} works again; its downloads resume.");
        NotifyChanged();
    }

    private TimeSpan AuthPauseFor(int failures)
    {
        long baseTicks = Math.Max(1, Tuning.AuthPause.Ticks);
        long maxTicks = Math.Max(baseTicks, Tuning.MaxAuthPause.Ticks);
        double ticks = Math.Min(baseTicks * Math.Pow(2, Math.Clamp(failures - 1, 0, 30)), maxTicks);
        return TimeSpan.FromTicks((long)ticks);
    }

    private static string Describe(TimeSpan pause) => pause.TotalSeconds switch
    {
        < 1 => $"{Math.Max(1, (int)pause.TotalMilliseconds)} ms",
        < 120 => $"{(int)Math.Round(pause.TotalSeconds)} s",
        _ => $"{(int)Math.Round(pause.TotalMinutes)} min",
    };

    /// <summary>
    /// Logs a transient failure of a server: a warning at the first failure after a good answer, but at most once per
    /// <see cref="DownloadTuning.TransientWarningInterval"/> per server, the rest at Debug level. A server that drops the
    /// connection now and then between good answers starts a new run of failures with every drop; without the interval
    /// each drop would be a warning. The next warning says how many failures were logged at Debug level only.
    /// </summary>
    private void LogTransientFailure(ServerSlot slot, string text)
    {
        bool warn;
        int quieted;
        lock (_lock)
        {
            long now = Tuning.Clock();
            warn = Volatile.Read(ref slot.FailureStreak) == 0
                   && (slot.TransientWarnedAt is not { } last || now - last >= Tuning.TransientWarningInterval.Ticks);
            quieted = slot.TransientQuieted;
            if (warn)
            {
                slot.TransientWarnedAt = now;
                slot.TransientQuieted = 0;
            }
            else
            {
                slot.TransientQuieted = quieted + 1;
            }
        }
        if (!warn) _log.Debug(LogSource, text);
        else if (quieted == 0) _log.Warn(LogSource, text);
        else _log.Warn(LogSource, $"{text} ({quieted} more failure(s) of {slot.Name} since the last warning are in the Debug log.)");
    }

    /// <summary>Waits 1, 2, 4 ... 30 s (doubling per consecutive failure of the server; reset by a success).</summary>
    private Task BackOffAsync(ServerSlot slot, CancellationToken stop)
    {
        int streak = Interlocked.Increment(ref slot.FailureStreak);
        double factor = Math.Pow(2, Math.Clamp(streak - 1, 0, 30));
        double ticks = Math.Min(Tuning.RetryBaseDelay.Ticks * factor, Tuning.MaxRetryDelay.Ticks);
        return Tuning.Delay(TimeSpan.FromTicks((long)Math.Max(0, ticks)), stop);
    }

    private static async Task WaitForSignalAsync(Task signal, TimeSpan timeout, CancellationToken stop)
    {
        try
        {
            await signal.WaitAsync(timeout, stop).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    private void RefreshPool(ServerSlot slot)
    {
        ServerConfig config;
        lock (_lock)
        {
            if (!slot.Active) return;
            config = slot.Config;
        }
        NntpConnectionPool? pool = null;
        try
        {
            pool = _pools.GetPool(config);
        }
        catch (ObjectDisposedException)
        {
            // The registry is shut down.
        }
        lock (_lock)
        {
            if (slot.Active && slot.Config == config) slot.Pool = pool;
        }
    }

    private string FileNameOf(FileState file)
    {
        lock (_lock) return file.File.FileName;
    }
}
