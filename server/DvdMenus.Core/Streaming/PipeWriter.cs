using System.Collections.Concurrent;

namespace DvdMenus.Core.Streaming;

/// <summary>
/// Feeds one of ffmpeg's inputs from its own thread. With two inputs, a blocking write to one
/// can deadlock against ffmpeg still probing the other, so the pump only ever queues.
/// </summary>
internal sealed class PipeWriter
{
    private readonly BlockingCollection<byte[]> _queue = new();
    private readonly Func<Stream> _open;
    private readonly Thread _thread;
    private volatile bool _failed;

    /// <param name="open">Opens the stream on the writer thread (opening a FIFO waits for its reader).</param>
    public PipeWriter(string name, Func<Stream> open)
    {
        _open = open;
        _thread = new Thread(Run) { IsBackground = true, Name = name };
        _thread.Start();
    }

    /// <summary>Set when the other end went away; later writes are dropped.</summary>
    public bool Failed => _failed;

    public bool Completed => _queue.IsAddingCompleted;

    public bool Write(byte[] buffer, int count)
    {
        if (_failed || _queue.IsAddingCompleted)
        {
            return false;
        }

        try
        {
            _queue.Add(buffer.AsSpan(0, count).ToArray());
            return true;
        }
        catch (InvalidOperationException)
        {
            return false; // the writer failed (or was completed) in the meantime
        }
    }

    /// <summary>Closes the stream once everything queued has been written.</summary>
    public void Complete()
    {
        if (!_queue.IsAddingCompleted)
        {
            _queue.CompleteAdding();
        }
    }

    /// <summary>Waits for the queue to drain and the stream to close.</summary>
    public bool Join(int timeoutMs) => _thread.Join(timeoutMs);

    private void Run()
    {
        Stream? stream = null;
        try
        {
            stream = _open();
            foreach (var block in _queue.GetConsumingEnumerable())
            {
                stream.Write(block, 0, block.Length);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            _failed = true;
            _queue.CompleteAdding();
        }
        finally
        {
            try
            {
                stream?.Dispose();
            }
            catch (IOException)
            {
                // broken pipe: ffmpeg already exited
            }
        }
    }
}
