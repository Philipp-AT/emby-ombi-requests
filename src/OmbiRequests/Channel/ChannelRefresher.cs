using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Plugins;

namespace OmbiRequests.Channel
{
    /// <summary>
    /// Keeps the channel filled: Emby itself only refreshes channels once a day, so a fresh install
    /// would show an empty folder and request states would lag behind for hours.
    /// </summary>
    public class ChannelRefresher : IServerEntryPoint
    {
        private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan Interval = TimeSpan.FromHours(3);
        /// <summary>
        /// The banners change right away (ChannelItemUpdater); the refresh only confirms the states, and it
        /// reads the whole channel, so requests within this time cause one refresh.
        /// </summary>
        private static readonly TimeSpan AfterRequestDelay = TimeSpan.FromMinutes(10);


        /// <summary>The lists of the requests page are loaded ahead: soon after the start, then before they get old.</summary>
        private static readonly TimeSpan WarmUpDelay = TimeSpan.FromSeconds(15);

        private Timer timer;
        private Timer warmUpTimer;

        public void Run()
        {
            timer = new Timer(_ => OmbiChannel.RequestRefresh(TimeSpan.Zero), null, StartupDelay, Interval);
            warmUpTimer = new Timer(_ => Task.Run(WarmUpAsync), null, WarmUpDelay, Interval);

            var plugin = Plugin.Instance;
            if (plugin != null)
            {
                plugin.RequestService.RequestChanged += OnRequestChanged;
            }
        }

        public void Dispose()
        {
            timer?.Dispose();
            warmUpTimer?.Dispose();
            OmbiChannel.Shutdown();
            var plugin = Plugin.Instance;
            if (plugin != null)
            {
                plugin.RequestService.RequestChanged -= OnRequestChanged;
            }
        }

        private static async Task WarmUpAsync()
        {
            var plugin = Plugin.Instance;
            try
            {
                await (plugin?.RequestService.WarmUpAsync(CancellationToken.None) ?? Task.CompletedTask).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                plugin.Logger.Debug("Loading the lists of the requests page ahead failed: {0}", ex.Message);
            }
        }

        private static void OnRequestChanged(object sender, EventArgs e)
        {
            OmbiChannel.RequestRefresh(AfterRequestDelay);
        }
    }
}
