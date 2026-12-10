using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.NetworkInformation;

namespace WtfNetWatch
{
    readonly record struct AdapterReading(DateTime Utc, double? Link, double? DownloadMbps, double? UploadMbps);

    sealed class AdapterHistory
    {
        internal static readonly TimeSpan Retention = TimeSpan.FromHours(2);
        const int MaxReadings = 2401;
        readonly Queue<AdapterReading> readings = new();
        long lastTimestamp;

        internal AdapterSnapshot LastKnown { get; private set; }
        internal AdapterSnapshot Current { get; private set; }
        internal DateTime LastSeenUtc { get; private set; }
        internal AdapterReading Latest { get; private set; }
        internal IEnumerable<AdapterReading> Readings => readings;

        internal void Record(AdapterSnapshot snapshot, DateTime utc, long timestamp)
        {
            double elapsed = Stopwatch.GetElapsedTime(lastTimestamp, timestamp).TotalSeconds;
            if (Current != null && elapsed > 15)
                readings.Enqueue(new AdapterReading(LastSeenUtc.AddSeconds(3), null, null, null));

            var previous = elapsed is > 0 and <= 15 ? Current : null;
            LastKnown = Current = snapshot;
            LastSeenUtc = utc;
            lastTimestamp = timestamp;

            double? link = snapshot.Status switch
            {
                OperationalStatus.Up => 1,
                OperationalStatus.Down or OperationalStatus.LowerLayerDown or OperationalStatus.NotPresent
                    or OperationalStatus.Dormant => 0,
                _ => null
            };
            Latest = new AdapterReading(utc, link,
                Rate(previous?.ReceivedBytes, snapshot.ReceivedBytes, elapsed),
                Rate(previous?.SentBytes, snapshot.SentBytes, elapsed));
            readings.Enqueue(Latest);
            Trim(utc);
        }

        internal void MarkMissing(DateTime utc)
        {
            if (Current != null)
            {
                Current = null;
                Latest = new AdapterReading(utc, null, null, null);
                readings.Enqueue(Latest);
            }
            Trim(utc);
        }

        void Trim(DateTime utc)
        {
            DateTime cutoff = utc - Retention;
            while (readings.TryPeek(out var first) && (first.Utc < cutoff || readings.Count > MaxReadings))
                readings.Dequeue();
        }

        static double? Rate(long? previous, long? current, double elapsed) =>
            previous.HasValue && current.HasValue && current.Value >= previous.Value
                ? (current.Value - previous.Value) * 8.0 / elapsed / 1_000_000
                : null;
    }
}
