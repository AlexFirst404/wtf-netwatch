using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;

namespace WtfNetWatch
{
    sealed record AdapterSnapshot(
        string Id, string Name, string Description, NetworkInterfaceType Type, OperationalStatus Status,
        string[] Addresses, string[] Gateways, long? LinkBitsPerSecond, long? ReceivedBytes, long? SentBytes);

    static class AdapterSnapshotSource
    {
        internal static AdapterSnapshot[] Read()
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces();
            var linuxCounters = OperatingSystem.IsLinux() ? ReadLinuxCounters() : null;
            var snapshots = new AdapterSnapshot[interfaces.Length];
            for (int i = 0; i < interfaces.Length; i++)
            {
                var adapter = interfaces[i];
                var (addresses, gateways) = ReadAddresses(adapter);
                var counters = linuxCounters == null
                    ? ReadWindowsCounters(adapter)
                    : linuxCounters.GetValueOrDefault(adapter.Name);
                long speed = adapter.Speed;
                snapshots[i] = new AdapterSnapshot(
                    adapter.Id, adapter.Name, adapter.Description, ReadType(adapter),
                    ReadStatus(adapter), addresses, gateways, ReadLinkSpeed(speed),
                    counters.Received, counters.Sent);
            }
            return snapshots;
        }

        static (string[] Addresses, string[] Gateways) ReadAddresses(NetworkInterface adapter)
        {
            try
            {
                var properties = adapter.GetIPProperties();
                return (FormatAddresses(properties.UnicastAddresses.Select(item => item.Address)),
                        FormatAddresses(properties.GatewayAddresses.Select(item => item.Address)));
            }
            catch (Exception ex) when (ex is NetworkInformationException or IOException or UnauthorizedAccessException)
            {
                // A changing interface can lose its IP configuration during the snapshot.
                return (Array.Empty<string>(), Array.Empty<string>());
            }
        }

        static string[] FormatAddresses(IEnumerable<IPAddress> addresses) =>
            addresses.Where(address => !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any))
                .Select(address => address.ToString()).Distinct(StringComparer.Ordinal).ToArray();

        static NetworkInterfaceType ReadType(NetworkInterface adapter)
        {
            if (OperatingSystem.IsLinux())
            {
                var path = Path.Join("/sys/class/net", adapter.Name);
                if (Directory.Exists(Path.Join(path, "wireless")) || Directory.Exists(Path.Join(path, "phy80211")))
                    return NetworkInterfaceType.Wireless80211;
                if (File.Exists(Path.Join(path, "tun_flags")))
                    return NetworkInterfaceType.Tunnel;
            }
            return adapter.NetworkInterfaceType;
        }

        static long? ReadLinkSpeed(long bitsPerSecond)
        {
            // Some Linux drivers return ETHTOOL's unsigned SPEED_UNKNOWN (-1 Mbps).
            if (bitsPerSecond <= 0 || (OperatingSystem.IsLinux() && bitsPerSecond == (long)uint.MaxValue * 1_000_000))
                return null;
            return bitsPerSecond;
        }

        static OperationalStatus ReadStatus(NetworkInterface adapter)
        {
            var status = adapter.OperationalStatus;
            if (!OperatingSystem.IsLinux() || status != OperationalStatus.Unknown) return status;

            // Some active Linux software interfaces leave operstate at UNKNOWN.
            // The kernel reports carrier only while the device is administratively up.
            try
            {
                if (File.ReadAllText(Path.Join("/sys/class/net", adapter.Name, "carrier")).Trim() == "1")
                    return OperationalStatus.Up;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return status;
        }

        static (long? Received, long? Sent) ReadWindowsCounters(NetworkInterface adapter)
        {
            try
            {
                var stats = adapter.GetIPStatistics();
                long received = stats.BytesReceived;
                long sent = stats.BytesSent;
                // The Windows loopback pseudo-interface can report zeros during traffic.
                // .NET also returns zeros when the adapter has no IPv4 interface index.
                if (received == 0 && sent == 0 &&
                    (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                     !adapter.Supports(NetworkInterfaceComponent.IPv4)))
                    return (null, null);
                return (received >= 0 ? received : null, sent >= 0 ? sent : null);
            }
            catch (NetworkInformationException)
            {
                return (null, null);
            }
        }

        static Dictionary<string, (long? Received, long? Sent)> ReadLinuxCounters()
        {
            var result = new Dictionary<string, (long? Received, long? Sent)>(StringComparer.Ordinal);
            Span<Range> fields = stackalloc Range[16];
            try
            {
                // The kernel lists all interfaces in one table. This avoids rereading
                // the entire table for every interface on hosts with many virtual links.
                foreach (string line in File.ReadLines("/proc/net/dev"))
                {
                    int separator = line.IndexOf(':');
                    if (separator <= 0) continue;

                    var values = line.AsSpan(separator + 1).Trim();
                    int count = values.Split(fields, ' ', StringSplitOptions.RemoveEmptyEntries);
                    if (count > 8 &&
                        long.TryParse(values[fields[0]], NumberStyles.None, CultureInfo.InvariantCulture, out long received) &&
                        long.TryParse(values[fields[8]], NumberStyles.None, CultureInfo.InvariantCulture, out long sent))
                        result[line[..separator].Trim()] = (received, sent);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return result;
        }
    }
}
