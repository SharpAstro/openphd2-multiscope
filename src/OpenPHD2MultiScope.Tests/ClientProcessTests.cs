using System.Net;
using System.Net.Sockets;
using Shouldly;
using Xunit;

namespace TianWen.OpenPHD2MultiScope.Tests;

/// <summary>
/// Asks the system these tests run on, which has its own way to tell. N.I.N.A. runs on Windows, the end-to-end checks on Linux.
/// Explicit, so not part of a plain <c>dotnet test</c>: they open connections. CI runs them on both.
/// </summary>
public sealed class ClientProcessTests
{
    private static readonly bool Tells = OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

    /// <summary>N.I.N.A. listens on a socket for IPv4, and asks on ones that can speak both.</summary>
    [Theory(Explicit = true)]
    [InlineData("127.0.0.1", AddressFamily.InterNetwork)]
    [InlineData("127.0.0.1", AddressFamily.InterNetworkV6)]
    [InlineData("::1", AddressFamily.InterNetworkV6)]
    public async Task AConnectionIsFoundInTheProcessThatOpenedIt(string address, AddressFamily family)
    {
        using var listener = new TcpListener(IPAddress.Parse(address), 0);
        listener.Start();
        using var client = new Socket(family, SocketType.Stream, ProtocolType.Tcp);
        if (family is AddressFamily.InterNetworkV6)
        {
            client.DualMode = true;
        }
        await client.ConnectAsync(listener.LocalEndpoint, TestContext.Current.CancellationToken);
        using var accepted = await listener.AcceptSocketAsync(TestContext.Current.CancellationToken);

        ClientProcess.Find(accepted.RemoteEndPoint.ShouldBeOfType<IPEndPoint>(), accepted.LocalEndPoint.ShouldBeOfType<IPEndPoint>())
            .ShouldBe(Tells ? Environment.ProcessId : null);
    }

    [Fact(Explicit = true)]
    public void AConnectionThisComputerDoesNotHaveIsNobodys()
        => ClientProcess.Find(new IPEndPoint(IPAddress.Parse("192.0.2.7"), 50123), new IPEndPoint(IPAddress.Loopback, 4410)).ShouldBeNull();

    [Fact(Explicit = true)]
    public void AProcessHasAName()
    {
        ClientProcess.NameOf(Environment.ProcessId).ShouldNotBeNullOrWhiteSpace();
        ClientProcess.NameOf(-1).ShouldBe("a program");
    }
}
