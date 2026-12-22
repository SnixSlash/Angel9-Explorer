using Angel9.Core.IO;

namespace Angel9.Tests;

public sealed class ByteReaderTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-tests-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void Reads_every_byte_across_buffer_refills()
    {
        byte[] data = TestData.Random(1000, seed: 1);
        var reader = new ByteReader(new MemoryByteSource(data), bufferSize: 64);

        byte[] read = new byte[data.Length];
        for (int i = 0; i < read.Length; i++)
        {
            read[i] = (byte)reader.ReadByte();
        }

        Assert.Equal(data, read);
        Assert.Equal(-1, reader.ReadByte());
        Assert.Equal(1000, reader.Position);
    }

    [Fact]
    public void Seek_moves_inside_and_outside_the_buffer()
    {
        byte[] data = TestData.Random(1000, seed: 2);
        var reader = new ByteReader(new MemoryByteSource(data), bufferSize: 64);

        reader.Seek(10);
        Assert.Equal(data[10], reader.ReadByte());
        reader.Seek(5);
        Assert.Equal(data[5], reader.ReadByte());
        reader.Seek(900);
        Assert.Equal(data[900], reader.ReadByte());
        reader.Seek(3);
        Assert.Equal(data[3], reader.ReadByte());
        reader.Seek(1000);
        Assert.Equal(-1, reader.ReadByte());
    }

    [Fact]
    public void Peek_does_not_consume()
    {
        byte[] data = TestData.Random(200, seed: 3);
        var reader = new ByteReader(new MemoryByteSource(data), bufferSize: 64);
        reader.Seek(60);

        ReadOnlySpan<byte> peeked = reader.Peek(32);

        Assert.True(peeked.Length >= 32);
        Assert.Equal(data.AsSpan(60, 32), peeked[..32]);
        Assert.Equal(60, reader.Position);

        reader.Seek(190);
        Assert.Equal(10, reader.Peek(32).Length);
    }

    [Fact]
    public void File_source_reads_by_position()
    {
        byte[] data = TestData.Random(5000, seed: 4);
        string path = Path.Combine(_directory, "data.bin");
        File.WriteAllBytes(path, data);
        using var source = new FileByteSource(path);

        byte[] buffer = new byte[100];

        Assert.Equal(5000, source.Length);
        Assert.Equal(100, source.Read(1234, buffer));
        Assert.Equal(data.AsSpan(1234, 100), buffer.AsSpan());
        Assert.Equal(50, source.Read(4950, buffer));
        Assert.Equal(data.AsSpan(4950), buffer.AsSpan(0, 50));
        Assert.Equal(0, source.Read(5000, buffer));
        Assert.Equal(0, source.Read(9999, buffer));
    }

    [Fact]
    public void Reads_after_dispose_fail_and_disposing_twice_is_harmless()
    {
        string path = Path.Combine(_directory, "closed.bin");
        File.WriteAllBytes(path, TestData.Random(1000, seed: 5));
        var source = new FileByteSource(path);

        source.Dispose();
        source.Dispose();

        Assert.Throws<ObjectDisposedException>(() => source.Read(0, new byte[10]));
        File.Delete(path); // closed
    }

    [Fact]
    public async Task The_file_is_closed_when_dispose_returns_even_with_reads_under_way()
    {
        // Closing a handle under a read only closes it once the read returns, so Dispose waits for
        // reads under way: right after it, the file can be renamed (which fails while it is open).
        // How often a read is caught mid-way depends on timing, so this catches a regression only sometimes.
        string path = Path.Combine(_directory, "busy.bin");
        File.WriteAllBytes(path, TestData.Random(16 << 20, seed: 9));
        for (int round = 0; round < 10; round++)
        {
            var source = new FileByteSource(path);
            using var started = new CountdownEvent(4);
            Task[] readers =
            [
                .. Enumerable.Range(0, 4).Select(n => Task.Run(() =>
                {
                    byte[] buffer = new byte[4 << 20];
                    started.Signal();
                    try
                    {
                        for (long offset = n * buffer.Length; ; offset = (offset + buffer.Length) % source.Length)
                        {
                            source.Read(offset, buffer);
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                        // Reads after Dispose fail; the loop ends.
                    }
                })),
            ];

            started.Wait(TestContext.Current.CancellationToken);
            source.Dispose();
            File.Move(path, path + ".moved");
            File.Move(path + ".moved", path);
            await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
    }
}
