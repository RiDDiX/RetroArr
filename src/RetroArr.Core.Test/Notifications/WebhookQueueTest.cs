using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using RetroArr.Core.Download;
using RetroArr.Core.Download.TrackedDownloads;
using RetroArr.Core.Notifications;

namespace RetroArr.Core.Test.Notifications
{
    [TestFixture]
    public class WebhookQueueTest
    {
        private sealed class Recorder : IWebhookService
        {
            public readonly BlockingCollection<WebhookEvents> Sent = new();

            public Task TriggerAsync(WebhookEvents eventType, object? data)
            {
                if (eventType == WebhookEvents.OnGameAdded) throw new InvalidOperationException("endpoint down");
                Sent.Add(eventType);
                return Task.CompletedTask;
            }

            public Task SendAsync(Webhook webhook, WebhookEvents eventType, object? data) => Task.CompletedTask;
        }

        [Test]
        public async Task AFailedEventDoesNotStopTheNext()
        {
            var recorder = new Recorder();
            await using var services = new ServiceCollection().AddSingleton<IWebhookService>(recorder).BuildServiceProvider();
            using var queue = new WebhookQueue(services.GetRequiredService<IServiceScopeFactory>());
            await queue.StartAsync(CancellationToken.None);

            queue.Post(WebhookEvents.OnGameAdded, new { });
            queue.Post(WebhookEvents.OnScanCompleted, new { });

            Assert.That(recorder.Sent.TryTake(out var sent, TimeSpan.FromSeconds(10)), Is.True);
            Assert.That(sent, Is.EqualTo(WebhookEvents.OnScanCompleted));
            await queue.StopAsync(CancellationToken.None);
        }

        [Test]
        public async Task ADownload_IsAnnouncedOnceForEachChange_AndOnlyWhenRetroArrSentIt()
        {
            var root = Path.Combine(Path.GetTempPath(), "retroarr_hooks_" + Path.GetRandomFileName());
            Directory.CreateDirectory(root);
            try
            {
                var recorder = new Recorder();
                await using var services = new ServiceCollection().AddSingleton<IWebhookService>(recorder).BuildServiceProvider();
                using var queue = new WebhookQueue(services.GetRequiredService<IServiceScopeFactory>());
                await queue.StartAsync(CancellationToken.None);
                var grabs = new DownloadPlatformTracker(root);
                grabs.Track("Contra USA", "nes");
                var tracked = new TrackedDownloadService(root, queue);

                void Seen(string id, string name, DownloadState state) =>
                    tracked.TrackDownload(new DownloadStatus { Id = id, Name = name, State = state }, 1, "client", grabs);
                Seen("other", "Somebody Elses Download", DownloadState.Downloading);
                Seen("other", "Somebody Elses Download", DownloadState.Error);
                Seen("mine", "Contra USA", DownloadState.Downloading);
                Seen("mine", "Contra USA", DownloadState.Downloading);
                Seen("mine", "Contra USA", DownloadState.Error);
                Seen("mine", "Contra USA", DownloadState.Error);
                queue.Post(WebhookEvents.OnScanCompleted, new { });

                var sent = new List<WebhookEvents>();
                while (sent.LastOrDefault() != WebhookEvents.OnScanCompleted && recorder.Sent.TryTake(out var next, TimeSpan.FromSeconds(10))) sent.Add(next);
                Assert.That(sent, Is.EqualTo(new[] { WebhookEvents.OnDownloadStarted, WebhookEvents.OnDownloadFailed, WebhookEvents.OnScanCompleted }));
                await queue.StopAsync(CancellationToken.None);
            }
            finally { Directory.Delete(root, true); }
        }
    }
}
