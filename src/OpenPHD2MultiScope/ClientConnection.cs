using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace TianWen.OpenPHD2MultiScope;

/// <summary>
/// One connection of an imaging program, which can have several (<see cref="Program"/>). Replies
/// and broadcast events are written from different tasks, so every write takes
/// <see cref="_writeGate"/>: two unguarded writes interleave their bytes and corrupt both lines. A
/// write that does not finish within the write timeout drops the client, so one stalled program
/// cannot hold up the events every other one is waiting for.
/// </summary>
internal sealed class ClientConnection(int id, Stream stream, IPEndPoint? remote, IPEndPoint? local, TimeSpan writeTimeout, ILogger logger) : IAsyncDisposable
{
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private int _closed;
    private int _requests;

    public ClientConnection(int id, Socket socket, TimeSpan writeTimeout, ILogger logger)
        : this(id, new NetworkStream(socket, ownsSocket: true), socket.RemoteEndPoint as IPEndPoint, socket.LocalEndPoint as IPEndPoint, writeTimeout, logger)
    {
    }

    public int Id { get; } = id;

    public IPEndPoint? RemoteEndPoint { get; } = remote;

    public IPEndPoint? LocalEndPoint { get; } = local;

    /// <summary>The program at the other end. It has the <see cref="Id"/> of the first connection it had.</summary>
    public ImagingProgram Program { get; set; } = new(id, process: null);

    /// <summary>How many requests came over it so far.</summary>
    public int Requests => Volatile.Read(ref _requests);

    public void CountRequest() => Interlocked.Increment(ref _requests);

    public Stream Stream => stream;

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>Writes one complete line. Returns <see langword="false"/> (and closes) if the client cannot take it.</summary>
    public async ValueTask<bool> SendAsync(ReadOnlyMemory<byte> line, CancellationToken cancellationToken)
    {
        if (IsClosed)
        {
            return false;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(writeTimeout);
        try
        {
            await _writeGate.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                await stream.WriteAsync(line, timeout.Token).ConfigureAwait(false);
                return true;
            }
            finally
            {
                _writeGate.Release();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Client {ClientId} ({RemoteEndPoint}) did not take a write within {WriteTimeout}, dropping it", Id, RemoteEndPoint, writeTimeout);
            Close();
            return false;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            logger.LogInformation("Client {ClientId} ({RemoteEndPoint}) went away while writing: {Reason}", Id, RemoteEndPoint, ex.Message);
            Close();
            return false;
        }
    }

    /// <summary>Closes the socket, which also ends a pending read. Safe to call more than once, from any thread.</summary>
    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            stream.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        Close();
        return ValueTask.CompletedTask;
    }

    public override string ToString() => Program.Process is { } process ? process.ToString() : $"#{Id} {RemoteEndPoint}";
}
