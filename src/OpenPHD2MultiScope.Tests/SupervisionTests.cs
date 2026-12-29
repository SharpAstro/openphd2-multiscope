using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using TianWen.Lib.Devices.Guider;
using Xunit;

namespace TianWen.OpenPHD2MultiScope.Tests;

public sealed class SupervisionTests
{
    /// <summary>
    /// TianWen's driver has PHD2 connect its equipment again with the next connection, unless it was told to disconnect in
    /// between. Here that is for the programs to ask (the end-to-end test looks at what a real PHD2 was told).
    /// </summary>
    [Fact]
    public async Task ADriverThatLostPhd2IsDisconnectedBeforeItConnectsAgain()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var connectedAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        List<string> calls = [];
        var guider = Substitute.For<IGuider>();
        guider.Connected.Returns(false); // lost by the first look at it
        guider.DriverInfo.Returns("PHD2 2.6.13");
        guider.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(new ValueTask<(string?, double)>(("Stopped", 0)));
        guider.DisconnectAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            calls.Add("disconnect");
            return ValueTask.CompletedTask;
        });
        guider.ConnectAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            calls.Add("connect");
            if (calls.Count == 1)
            {
                return ValueTask.CompletedTask;
            }
            connectedAgain.TrySetResult();
            return new ValueTask(Task.Delay(Timeout.Infinite, stop.Token));
        });
        var options = new ProxyOptions("localhost", 1, IPAddress.Loopback, 0, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1));
        var server = new ProxyServer(guider, new FakePhd2(), options, NullLogger.Instance, TimeProvider.System);

        var supervision = server.SuperviseGuiderAsync(stop.Token);
        await connectedAgain.Task.WaitAsync(stop.Token);
        await stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(supervision);

        calls.ShouldBe(["connect", "disconnect", "connect"]);

        // PHD2 can be guiding already, and the driver tells the errors of a step only once it knows the scale.
        await guider.Received(1).PixelScaleAsync(Arg.Any<CancellationToken>());
    }
}
