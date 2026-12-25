using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace OmbiRequests
{
    /// <summary>One list of the channel at its last build.</summary>
    public class ChannelListInfo
    {
        public string Name { get; set; }

        /// <summary>Titles in the folder (after the status filter).</summary>
        public int Shown { get; set; }

        /// <summary>Titles Ombi delivered (catalog: titles in the catalog).</summary>
        public int Loaded { get; set; }
    }

    /// <summary>
    /// What the plugin did recently, for the diagnostics section of the settings page (in memory, since
    /// Emby's start). Details are in Emby's log.
    /// </summary>
    public static class Diagnostics
    {
        private static readonly object Lock = new object();
        private static Tuple<DateTime, string> lastError;
        private static Tuple<DateTime, TimeSpan, IList<ChannelListInfo>> lastChannelLists;

        /// <summary>"boss (de)": the Ombi user channel and catalog load as; null if not determined yet.</summary>
        public static string ContentIdentity { get; set; }

        public static DateTime? LastNotificationCheck { get; set; }

        public static int NotificationsSent { get; set; }

        // What the plugin makes Emby and Ombi do, to judge whether it can be the reason for a slow server.
        private static readonly DateTime CountedSince = DateTime.UtcNow;
        private static int refreshes, refreshesSkipped, folderReads, itemsSent, itemWrites, libraryReads, ombiCalls, ombiWaiting, ombiWaitingMax;
        private static long refreshMs, libraryMs, ombiWaitMs;

        /// <summary>Emby read the channel because the plugin asked for it.</summary>
        public static void Refreshed(TimeSpan duration)
        {
            Interlocked.Increment(ref refreshes);
            Interlocked.Add(ref refreshMs, (long)duration.TotalMilliseconds);
        }

        /// <summary>Nothing had changed, so Emby did not have to read the channel.</summary>
        public static void RefreshSkipped() => Interlocked.Increment(ref refreshesSkipped);

        /// <param name="changed">Items Emby writes again.</param>
        public static void FolderRead(int changed)
        {
            Interlocked.Increment(ref folderReads);
            Interlocked.Add(ref itemsSent, changed);
        }

        /// <summary>The plugin wrote a channel item itself.</summary>
        public static void ItemWritten() => Interlocked.Increment(ref itemWrites);

        /// <summary>All movies or all series of the library were read.</summary>
        public static void LibraryRead(TimeSpan duration)
        {
            Interlocked.Increment(ref libraryReads);
            Interlocked.Add(ref libraryMs, (long)duration.TotalMilliseconds);
        }

        public static void OmbiCallQueued()
        {
            var waiting = Interlocked.Increment(ref ombiWaiting);
            int max;
            while (waiting > (max = Volatile.Read(ref ombiWaitingMax)) && Interlocked.CompareExchange(ref ombiWaitingMax, waiting, max) != max)
            {
            }
        }

        public static void OmbiCallStarted(TimeSpan waited)
        {
            Interlocked.Decrement(ref ombiWaiting);
            Interlocked.Increment(ref ombiCalls);
            Interlocked.Add(ref ombiWaitMs, (long)waited.TotalMilliseconds);
        }

        /// <summary>The counters since Emby's start in one line, for the settings page and Emby's log.</summary>
        public static string Load => string.Format(CultureInfo.InvariantCulture,
            "In {0:0.0} h: {1:N0} channel refreshes ({2:N0} s in total) and {3:N0} skipped because nothing had changed, {4:N0} folders read, "
            + "{5:N0} changed items sent to Emby, {6:N0} items written by the plugin, library read {7:N0} times ({8:N0} s in total), "
            + "{9:N0} calls to Ombi (waited {10:N0} s for a free slot in total, at most {11:N0} at once).",
            (DateTime.UtcNow - CountedSince).TotalHours, refreshes, Interlocked.Read(ref refreshMs) / 1000, refreshesSkipped, folderReads,
            itemsSent, itemWrites, libraryReads, Interlocked.Read(ref libraryMs) / 1000, ombiCalls, Interlocked.Read(ref ombiWaitMs) / 1000, ombiWaitingMax);

        public static void Error(string message)
        {
            lock (Lock)
            {
                lastError = Tuple.Create(DateTime.UtcNow, message);
            }
        }

        public static Tuple<DateTime, string> LastError
        {
            get
            {
                lock (Lock)
                {
                    return lastError;
                }
            }
        }

        /// <param name="lists">Titles per list, in display order.</param>
        public static void ChannelLists(DateTime started, TimeSpan duration, IList<ChannelListInfo> lists)
        {
            lock (Lock)
            {
                lastChannelLists = Tuple.Create(started, duration, lists);
            }
        }

        public static Tuple<DateTime, TimeSpan, IList<ChannelListInfo>> LastChannelLists
        {
            get
            {
                lock (Lock)
                {
                    return lastChannelLists;
                }
            }
        }
    }
}
