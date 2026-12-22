using Angel9.Core;
using Angel9.Core.Archives;

namespace Angel9.Tests;

public sealed class FileProbeTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-tests-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string Write(string name, byte[] content)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    [Fact]
    public void Probes_a_synthetic_archive()
    {
        byte[] content = new byte[4096];
        "9FPR"u8.CopyTo(content);
        content[5] = 0x10; // data offset 0x1000
        string path = Write("synthetic.rpf", content);

        ProbeResult result = FileProbe.Probe(path);

        Assert.Equal(path, result.Path);
        Assert.Equal(4096, result.Length);
        Assert.Equal(FileKind.Archive, result.Kind);
        Assert.Equal(new Rpf9Header(0x1000), result.Header);
    }

    [Fact]
    public void Probes_a_file_shorter_than_the_header()
    {
        string path = Write("short.rpf", [.. "9FPR"u8]);

        ProbeResult result = FileProbe.Probe(path);

        Assert.Equal(4, result.Length);
        Assert.Equal(FileKind.Archive, result.Kind);
        Assert.Null(result.Header);
    }

    [Fact]
    public void Probes_an_empty_file()
    {
        ProbeResult result = FileProbe.Probe(Write("empty.bin", []));

        Assert.Equal(0, result.Length);
        Assert.Equal(FileKind.Unknown, result.Kind);
        Assert.Null(result.Header);
    }

    [Fact]
    public void Missing_file_throws()
    {
        Assert.Throws<FileNotFoundException>(() => FileProbe.Probe(Path.Combine(_directory, "missing.rpf")));
    }
}
