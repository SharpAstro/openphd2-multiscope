using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace TianWen.OpenPHD2MultiScope;

/// <summary>
/// The program on this computer that a connection comes from. N.I.N.A. up to 3.2 opens a new connection for every request, so
/// the connection does not tell who asks. The process does.
/// </summary>
internal readonly record struct ClientProcess(int Id, string Name)
{
    private const int ErrorInsufficientBuffer = 122;
    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidConnections = 4;

    public override string ToString() => $"{Name} (process {Id})";

    /// <summary>
    /// The process at the other end of a connection from <paramref name="client"/> to <paramref name="proxy"/>, or
    /// <see langword="null"/> when that is on another computer, or the system does not say (macOS; on Linux, a process of
    /// another user).
    /// </summary>
    public static int? Find(IPEndPoint client, IPEndPoint proxy)
    {
        try
        {
            return OperatingSystem.IsWindows() ? FindOnWindows(client, proxy)
                : OperatingSystem.IsLinux() ? FindOnLinux(client, proxy)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static string NameOf(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return "a program"; // it ended meanwhile, or does not let itself be looked at
        }
    }

    private static int? FindOnWindows(IPEndPoint client, IPEndPoint proxy)
    {
        // Rows of MIB_TCPROW_OWNER_PID and MIB_TCP6ROW_OWNER_PID, behind their number. Ports are in network order.
        return Search(AfInet, rowSize: 24, addressSize: 4, local: 4, localPort: 8, remote: 12, remotePort: 16, owner: 20)
            ?? Search(AfInet6, rowSize: 56, addressSize: 16, local: 0, localPort: 20, remote: 24, remotePort: 44, owner: 52);

        int? Search(int family, int rowSize, int addressSize, int local, int localPort, int remote, int remotePort, int owner)
        {
            var table = TcpTable(family);
            var rows = table.Length < sizeof(int) ? 0 : BinaryPrimitives.ReadInt32LittleEndian(table);
            for (var i = 0; i < rows; i++)
            {
                var row = table.AsSpan(sizeof(int) + i * rowSize, rowSize);
                if (BinaryPrimitives.ReadUInt16BigEndian(row[localPort..]) == client.Port
                    && BinaryPrimitives.ReadUInt16BigEndian(row[remotePort..]) == proxy.Port
                    && IsSame(new IPAddress(row.Slice(local, addressSize)), client.Address)
                    && IsSame(new IPAddress(row.Slice(remote, addressSize)), proxy.Address)
                    && BinaryPrimitives.ReadInt32LittleEndian(row[owner..]) is > 0 and var id)
                {
                    return id;
                }
            }
            return null;
        }
    }

    private static byte[] TcpTable(int family)
    {
        byte[] table = [];
        var size = 0;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            switch (GetExtendedTcpTable(table, ref size, 0, family, TcpTableOwnerPidConnections, 0))
            {
                case 0:
                    return table;
                case ErrorInsufficientBuffer:
                    table = new byte[size + 4096]; // it can grow until it is asked for again
                    size = table.Length;
                    break;
                default:
                    return [];
            }
        }
        return [];
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int GetExtendedTcpTable([Out] byte[] table, ref int size, int sorted, int family, int tableClass, int reserved);

    private static int? FindOnLinux(IPEndPoint client, IPEndPoint proxy)
    {
        // Linux reads these out while they change: a connection can be missing while others come and go. One of this computer is there.
        var isHere = IPAddress.IsLoopback(client.Address) || IsSame(client.Address, proxy.Address);
        string? inode = null;
        for (var attempt = 0; inode is null && attempt < (isHere ? 5 : 1); attempt++)
        {
            // A socket that can speak both is in the second one, also where it speaks IPv4.
            inode = InodeIn("/proc/net/tcp") ?? InodeIn("/proc/net/tcp6");
        }
        if (inode is null)
        {
            return null;
        }

        var link = $"socket:[{inode}]";
        foreach (var folder in Directory.EnumerateDirectories("/proc"))
        {
            if (int.TryParse(Path.GetFileName(folder), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && Holds(folder))
            {
                return id;
            }
        }
        return null;

        // "sl local_address rem_address st tx_queue:rx_queue tr:tm->when retrnsmt uid timeout inode ..."
        string? InodeIn(string table)
        {
            foreach (var line in File.ReadLines(table).Skip(1))
            {
                var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length > 9 && IsAt(fields[1], client) && IsAt(fields[2], proxy) && fields[9] is not "0")
                {
                    return fields[9];
                }
            }
            return null;
        }

        bool Holds(string process)
        {
            try
            {
                return Directory.EnumerateFileSystemEntries(Path.Combine(process, "fd")).Any(file => new FileInfo(file).LinkTarget == link);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false; // somebody else's, or it ended meanwhile
            }
        }
    }

    /// <summary>Whether <paramref name="text"/> is that address: <c>0100007F:113A</c> is 127.0.0.1:4410, each 4 bytes read as one number.</summary>
    private static bool IsAt(string text, IPEndPoint endPoint)
    {
        var colon = text.IndexOf(':');
        if (colon is not (8 or 32) || !ushort.TryParse(text.AsSpan(colon + 1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var port) || port != endPoint.Port)
        {
            return false;
        }

        Span<byte> address = stackalloc byte[colon / 2];
        for (var i = 0; i < address.Length; i += sizeof(uint))
        {
            if (!uint.TryParse(text.AsSpan(i * 2, 8), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var number))
            {
                return false;
            }
            BitConverter.TryWriteBytes(address[i..], number);
        }
        return IsSame(new IPAddress(address), endPoint.Address);
    }

    /// <summary>The same address, whether it is written as IPv4 or as IPv4 in IPv6, and whichever network card it is on.</summary>
    private static bool IsSame(IPAddress a, IPAddress b) => a.MapToIPv6().GetAddressBytes().AsSpan().SequenceEqual(b.MapToIPv6().GetAddressBytes());
}
