namespace Gleaner.Shell;

/// <summary>Result of <see cref="DataFolderLock.TryAcquire"/>.</summary>
internal enum FolderLockStatus
{
    /// <summary>This process holds the lock.</summary>
    Acquired,

    /// <summary>Another process holds the lock: another Gleaner uses the data folder.</summary>
    InUse,

    /// <summary>The lock file cannot be created or opened (read-only folder, no permission): the caller goes on unlocked.</summary>
    Unavailable,
}

/// <summary>
/// Exclusive use of a data folder by one process: "gleaner.lock" in the folder, opened with FileShare.None and held
/// until <see cref="Dispose"/> or the end of the process (the file is deleted when its handle closes, a crash included).
/// An open file is seen by every process that reaches the folder, unlike the named mutex of <see cref="SingleInstance"/>
/// (one Windows session, one spelling of the path): other sessions (Remote Desktop, a second signed-in user), other
/// spellings of the same folder (UNC path and mapped drive, subst, junctions) and, on a network share, other computers.
/// The mutex and its pipe stay in use for handing NZB files to the instance of the same session.
/// </summary>
internal sealed class DataFolderLock : IDisposable
{
    public const string FileName = "gleaner.lock";

    private const int ErrorSharingViolation = unchecked((int)0x80070020);
    private const int ErrorLockViolation = unchecked((int)0x80070021);

    private FileStream? _stream;

    private DataFolderLock(string filePath, FileStream stream)
    {
        FilePath = filePath;
        _stream = stream;
    }

    /// <summary>The lock file.</summary>
    public string FilePath { get; }

    /// <summary>
    /// Takes the lock of <paramref name="folder"/> (which must exist). On <see cref="FolderLockStatus.Unavailable"/>,
    /// <paramref name="error"/> says why.
    /// </summary>
    public static FolderLockStatus TryAcquire(string folder, out DataFolderLock? folderLock, out string? error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        string path = Path.Combine(folder, FileName);
        folderLock = null;
        error = null;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 0,
                    FileOptions.DeleteOnClose);
                folderLock = new DataFolderLock(path, stream);
                return FolderLockStatus.Acquired;
            }
            catch (IOException ex) when (IsSharingViolation(ex))
            {
                return FolderLockStatus.InUse;
            }
            catch (UnauthorizedAccessException) when (attempt < 3)
            {
                // Also the answer for a moment while the previous holder's lock file is being deleted.
                Thread.Sleep(50);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = ex.Message;
                return FolderLockStatus.Unavailable;
            }
        }
    }

    /// <summary>True for "the file is used by another process" (sharing or lock violation).</summary>
    public static bool IsSharingViolation(IOException ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        return ex.HResult is ErrorSharingViolation or ErrorLockViolation;
    }

    public void Dispose() => Interlocked.Exchange(ref _stream, null)?.Dispose();
}
