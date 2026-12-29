// What N.I.N.A.'s PHD2 client needs of the rest of N.I.N.A., and of WPF, and no more. What N.I.N.A. shows to its user and
// writes to its log goes to the output.
#nullable enable
using System;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;

namespace System.Windows
{
    public enum ResizeMode { NoResize }
    public enum WindowStyle { SingleBorderWindow }
}

namespace System.Windows.Media
{
    public class ImageSource;
}

namespace System.Windows.Threading
{
    internal class Unused;
}

namespace ASCOM.Common.Helpers
{
    internal class Unused;
}

namespace Accord
{
    internal class Unused;
}

namespace NINA
{
    using System.Linq;
    using System.Net.NetworkInformation;

    /// <summary>
    /// N.I.N.A. looks for its connection in the system's list, and gives it up when it finds it there twice. That does not happen
    /// on Windows. Linux reads the list out while it changes, so while others come and go, one can be in it twice. N.I.N.A.'s
    /// files find this class before .NET's, since it is in their own namespace.
    /// </summary>
    internal sealed class IPGlobalProperties
    {
        public static IPGlobalProperties GetIPGlobalProperties() => new();

        public TcpConnectionInformation[] GetActiveTcpConnections()
            => [.. System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
                .DistinctBy(connection => (connection.LocalEndPoint, connection.RemoteEndPoint))];
    }
}

namespace NINA.Astrometry
{
    public record Coordinates(double RADegrees, double Dec);

    public static class AstroUtil
    {
        public const double SIDEREAL_RATE = 15.041067178669;
        public static double EuclidianModulus(double x, double y) => (x % y + y) % y;
    }
}

namespace NINA.Core.Locale
{
    public class Loc
    {
        public static Loc Instance { get; } = new();
        public string this[string key] => key;
    }
}

namespace NINA.Core.Model
{
    public class ApplicationStatus
    {
        public enum StatusProgressType { Percent, ValueOfMaxValue }
        public string? Status { get; set; }
        public string? Status2 { get; set; }
        public double Progress2 { get; set; }
        public int MaxProgress2 { get; set; }
        public StatusProgressType ProgressType2 { get; set; }
    }
}

namespace NINA.Core.Utility
{
    internal static class Output
    {
        public static void Write(string line)
        {
            lock (Console.Out)
            {
                Console.WriteLine(line);
                Console.Out.Flush();
            }
        }
    }

    public static class Logger
    {
        public static void Trace(string text) { }
        public static void Debug(string text) { }
        public static void Info(string text) => Output.Write($"log: {text}");
        public static void Warning(string text) => Output.Write($"log warning: {text}");
        public static void Error(string text) => Output.Write($"log error: {text}");
        public static void Error(Exception ex) => Output.Write($"log error: {ex.GetType().Name}: {ex.Message}");
        public static void Error(string text, Exception ex) => Output.Write($"log error: {text} {ex.GetType().Name}: {ex.Message}");
    }

    public class FileDialog
    {
        public string FileName { get; } = "";
        public bool? ShowDialog() => false;
    }

    public static class CoreUtil
    {
        /// <summary>As in N.I.N.A., tells how long it really was, which its patience with a dither is counted in.</summary>
        public static async Task<TimeSpan> Delay(int milliseconds, CancellationToken token)
        {
            var start = DateTime.UtcNow;
            await Task.Delay(milliseconds, token);
            return DateTime.UtcNow - start;
        }

        public static FileDialog GetFilteredFileDialog(string path, string name, string filter) => new();
    }

    public class AsyncObservableCollection<T> : ObservableCollection<T>;
}

namespace NINA.Core.Utility.Notification
{
    using NINA.Core.Utility;

    public static class Notification
    {
        public static void ShowError(string text) => Output.Write($"SHOWN error: {text}");
        public static void ShowWarning(string text) => Output.Write($"SHOWN warning: {text}");
        public static void ShowInformation(string text) => Output.Write($"SHOWN information: {text}");
        public static void ShowExternalWarning(string text, string title) => Output.Write($"SHOWN warning: {text}");
    }
}

namespace NINA.Core.Utility.WindowService
{
    public interface IWindowService
    {
        Task ShowDialog(object content, string title, System.Windows.ResizeMode resizeMode, System.Windows.WindowStyle style);
    }

    public interface IWindowServiceFactory
    {
        IWindowService Create();
    }
}

namespace NINA.Profile.Interfaces
{
    public interface IProfileService
    {
        IProfile ActiveProfile { get; }
    }

    public interface IProfile
    {
        GuiderSettings GuiderSettings { get; }
    }

    /// <summary>
    /// With N.I.N.A.'s own defaults, except for the settling, which is to take less time here. Not too little: N.I.N.A. looks
    /// once a second whether the guiding has begun, and an end of the settling that came before it noticed, it waits for in vain.
    /// </summary>
    public class GuiderSettings
    {
        public string PHD2ServerUrl { get; set; } = "localhost";
        public int PHD2ServerPort { get; set; }
        public int PHD2InstanceNumber { get; set; } = 1;
        public int? PHD2ProfileId { get; set; }
        public string PHD2Path { get; set; } = "";
        public int PHD2ROIPct { get; set; } = 100;
        public double DitherPixels { get; set; } = 5;
        public bool DitherRAOnly { get; set; }
        public double SettlePixels { get; set; } = 1.5;
        public int SettleTime { get; set; } = 4;
        public int SettleTimeout { get; set; } = 12;
        public bool AutoRetryStartGuiding { get; set; }
        public int AutoRetryStartGuidingTimeoutSeconds { get; set; } = 300;
    }
}
