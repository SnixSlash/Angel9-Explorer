using Microsoft.Win32.SafeHandles;

namespace Angel9.Core.IO;

/// <summary>
/// A file read by position, so nothing is loaded up front and any number of readers can
/// share it. The length is fixed when the file is opened.
/// </summary>
public sealed class FileByteSource : IByteSource, IDisposable
{
    private readonly SafeFileHandle _handle;
    private int _readers;
    private int _disposed;

    public FileByteSource(string path)
    {
        Path = System.IO.Path.GetFullPath(path);

        // ReadWrite sharing lets us open files another process still has open for writing.
        _handle = File.OpenHandle(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Length = RandomAccess.GetLength(_handle);
    }

    public string Path { get; }

    public long Length { get; }

    /// <exception cref="ObjectDisposedException">The file has been closed.</exception>
    public int Read(long offset, Span<byte> destination)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);

        // Counted before the check, so Dispose either sees this read and waits, or this read sees Dispose.
        Interlocked.Increment(ref _readers);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (offset >= Length)
            {
                return 0;
            }

            destination = destination[..(int)Math.Min(destination.Length, Length - offset)];
            int total = 0;
            while (total < destination.Length)
            {
                int read = RandomAccess.Read(_handle, destination[total..], offset + total);
                if (read == 0)
                {
                    break; // the file shrank after we opened it
                }

                total += read;
            }

            return total;
        }
        finally
        {
            Interlocked.Decrement(ref _readers);
        }
    }

    /// <summary>
    /// Closes the file. Reads already under way on other threads finish first, so the file is
    /// closed (and can be deleted) when this returns; reads started later throw.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var wait = new SpinWait();
        while (Volatile.Read(ref _readers) != 0)
        {
            wait.SpinOnce();
        }

        _handle.Dispose();
    }
}
