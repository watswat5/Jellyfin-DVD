using System.IO.Pipes;

namespace DvdMenus.Core.Native;

/// <summary>
/// A named pipe ffmpeg reads as a second input: a FIFO on Linux and macOS, a Windows named pipe
/// (<c>\\.\pipe\...</c>) on Windows. Create it before ffmpeg starts, so ffmpeg finds it.
/// </summary>
internal sealed class VideoPipe : IDisposable
{
    private readonly NamedPipeServerStream? _server; // Windows only
    private readonly string? _pipeName;

    public VideoPipe(string directory, string prefix)
    {
        if (OperatingSystem.IsWindows())
        {
            _pipeName = $"dvdmenus-{prefix}-{Guid.NewGuid():N}";
            Path = $@"\\.\pipe\{_pipeName}";
            _server = new NamedPipeServerStream(
                _pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.None, 0, 1 << 20);
        }
        else
        {
            Path = System.IO.Path.Combine(directory, prefix + ".video");
            File.Delete(Path);
            LibC.MkFifo(Path);
        }
    }

    /// <summary>What ffmpeg is given as the input's file name.</summary>
    public string Path { get; }

    /// <summary>Waits for ffmpeg to open its end and returns the writing end. Call on the writer thread.</summary>
    public Stream OpenWriter()
    {
        if (_server is not null)
        {
            _server.WaitForConnection();
            return _server;
        }

        return new FileStream(Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, bufferSize: 0);
    }

    /// <summary>
    /// Frees a writer stuck in <see cref="OpenWriter"/> because ffmpeg died before opening its end:
    /// briefly being the reader lets the wait return (and the writes then fail).
    /// </summary>
    public void ReleaseWaitingWriter()
    {
        if (_server is null)
        {
            LibC.TouchReadEnd(Path);
            return;
        }

        try
        {
            using var client = new NamedPipeClientStream(".", _pipeName!, PipeDirection.In);
            client.Connect(100);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException)
        {
            // already connected, or gone
        }
    }

    public void Dispose()
    {
        if (_server is not null)
        {
            _server.Dispose();
            return;
        }

        try
        {
            File.Delete(Path);
        }
        catch (IOException)
        {
            // the run directory is removed with the session anyway
        }
    }
}
