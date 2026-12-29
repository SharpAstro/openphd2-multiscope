using System.Net.Sockets;
using System.Text.Json;
using TianWen.Lib.Devices.Guider;

namespace TianWen.OpenPHD2MultiScope;

/// <summary>PHD2, asked in its own words. TianWen's driver has only the requests that TianWen makes.</summary>
internal interface IPhd2
{
    /// <summary>Puts a request to PHD2 as it is, and gives PHD2's whole answer as it is, with the result or the error in it.</summary>
    /// <exception cref="GuiderException">PHD2 is not there, or went away before it answered.</exception>
    /// <exception cref="TimeoutException">PHD2 hangs.</exception>
    Task<JsonElement> AskAsync(string method, JsonElement? parameters, CancellationToken cancellationToken);
}

/// <summary>
/// Asks PHD2 over a new connection for every request, as N.I.N.A. up to 3.2 does. The first line that is not an event is then
/// the answer, and between two requests there is no connection to watch, or to keep empty of the events PHD2 sends to all.
/// </summary>
internal sealed class Phd2Link(Func<CancellationToken, ValueTask<Stream>> connect, TimeProvider timeProvider) : IPhd2
{
    /// <summary>PHD2 answers within milliseconds. This is the patience TianWen's driver has with it, too.</summary>
    internal static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(30);

    public Phd2Link(string host, int port, TimeProvider timeProvider) : this(cancellationToken => ConnectAsync(host, port, cancellationToken), timeProvider)
    {
    }

    public async Task<JsonElement> AskAsync(string method, JsonElement? parameters, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(ReplyTimeout, timeProvider);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            using var stream = await connect(either.Token).ConfigureAwait(false);
            await stream.WriteAsync(RpcRequest.Write(method, parameters), either.Token).ConfigureAwait(false);

            using var reader = new LineReader(stream);
            while (await reader.ReadLineAsync(either.Token).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }
                using var message = JsonDocument.Parse(line);
                if (message.RootElement is { ValueKind: JsonValueKind.Object } answer && !answer.TryGetProperty("Event", out _))
                {
                    return answer.Clone();
                }
            }
            throw new GuiderException($"PHD2 closed the connection without an answer to '{method}'");
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"PHD2 did not answer '{method}' within {ReplyTimeout.TotalSeconds:0} s", ex);
        }
        catch (Exception ex) when (ex is SocketException or IOException or InvalidDataException or JsonException)
        {
            throw new GuiderException($"PHD2 cannot be asked for '{method}': {ex.Message}", ex);
        }
    }

    private static async ValueTask<Stream> ConnectAsync(string host, int port, CancellationToken cancellationToken)
    {
        // PHD2 listens on IPv4 only. Without this, "localhost" is tried on IPv6 first, which costs 2 s on Windows.
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
