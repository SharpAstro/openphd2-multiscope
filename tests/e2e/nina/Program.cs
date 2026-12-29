// One N.I.N.A.: it takes a command per line on its input, and tells how each went and what it would have shown to its user.
//
//   nina-client <port>
#nullable enable
using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using NINA.Core.Model;
using NINA.Core.Utility;
using NINA.Equipment.Equipment.MyGuider.PHD2;
using NINA.Profile.Interfaces;

var settings = new GuiderSettings { PHD2ServerPort = int.Parse(args[0], CultureInfo.InvariantCulture) };
var guider = new PHD2Guider(new ProfileService(new Profile(settings)), null);
var steps = 0;
guider.GuideEvent += (_, _) => Interlocked.Increment(ref steps);
IProgress<ApplicationStatus>? progress = null;

while (Console.ReadLine() is { } command)
{
    var watch = Stopwatch.StartNew();
    string result;
    try
    {
        // What the steps of a sequence call: "Start guiding" with and without "Force calibration", "Dither", "Stop guiding",
        // and the star selection of a meridian flip.
        result = command switch
        {
            "connect" => (await guider.Connect(CancellationToken.None)).ToString(),
            "guide" => (await guider.StartGuiding(false, progress, CancellationToken.None)).ToString(),
            "calibrate" => (await guider.StartGuiding(true, progress, CancellationToken.None)).ToString(),
            "dither" => (await guider.Dither(progress, CancellationToken.None)).ToString(),
            "stop" => (await guider.StopGuiding(CancellationToken.None)).ToString(),
            "select" => (await guider.AutoSelectGuideStar()).ToString(),
            "profile" => $"{guider.SelectedProfile?.Id} {guider.SelectedProfile?.Name}",
            "steps" => steps.ToString(CultureInfo.InvariantCulture),
            _ => "unknown command",
        };
    }
    catch (Exception ex)
    {
        result = $"{ex.GetType().Name}: {ex.Message}";
    }
    Output.Write($"DONE {command} = {result} after {watch.Elapsed.TotalSeconds:0.0} s");
}

internal sealed record Profile(GuiderSettings GuiderSettings) : IProfile;
internal sealed record ProfileService(IProfile ActiveProfile) : IProfileService;
