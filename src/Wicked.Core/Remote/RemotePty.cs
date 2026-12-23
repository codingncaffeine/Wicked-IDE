using Wicked.Core.Terminal;

namespace Wicked.Core.Remote;

/// <summary>A terminal whose shell runs on the other side: the pty is that of the connecting program here.</summary>
internal sealed class RemotePty(IPty inner, Action ended) : IPty
{
    private int _ended;

    public int ProcessId => inner.ProcessId;

    public Task<int> Exited => inner.Exited;

    public void Write(ReadOnlySpan<byte> data) => inner.Write(data);

    public void Resize(int columns, int rows) => inner.Resize(columns, rows);

    public void Kill()
    {
        End();
        inner.Kill();
    }

    public void Dispose()
    {
        End();
        inner.Dispose();
    }

    private void End()
    {
        if (!inner.Exited.IsCompleted && Interlocked.Exchange(ref _ended, 1) == 0) ended();
    }
}
