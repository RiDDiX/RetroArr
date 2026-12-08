using System.Threading;
using NUnit.Framework;
using RetroArr.Core.MetadataSource.Gog;

namespace RetroArr.Core.Test.Gog
{
    [TestFixture]
    public class GogDownloadTrackerTest
    {
        private GogDownloadTracker _tracker = null!;

        [SetUp]
        public void Setup()
        {
            _tracker = new GogDownloadTracker();
        }

        [Test]
        public void Start_AddsDownload_ReturnsCancellationToken()
        {
            var ct = _tracker.Start("abc", "Witcher 3", "setup.exe", "/tmp/setup.exe", 1000);
            var status = _tracker.Get("abc");

            Assert.That(status, Is.Not.Null);
            Assert.That(status!.GameTitle, Is.EqualTo("Witcher 3"));
            Assert.That(status.FileName, Is.EqualTo("setup.exe"));
            Assert.That(status.TotalBytes, Is.EqualTo(1000));
            Assert.That(status.State, Is.EqualTo(GogDownloadState.Downloading));
            Assert.That(ct.CanBeCanceled, Is.True);
            Assert.That(ct.IsCancellationRequested, Is.False);
        }

        [Test]
        public void UpdateProgress_TracksBytes()
        {
            _tracker.Start("abc", "Game", "file.exe", "/tmp/file.exe", 1000);
            _tracker.UpdateProgress("abc", 500);

            var status = _tracker.Get("abc");
            Assert.That(status!.BytesDownloaded, Is.EqualTo(500));
            Assert.That(status.ProgressPercent, Is.EqualTo(50.0).Within(0.01));
        }

        [Test]
        public void MarkCompleted_SetsState()
        {
            _tracker.Start("abc", "Game", "file.exe", "/tmp/file.exe", 1000);
            _tracker.MarkCompleted("abc");

            var status = _tracker.Get("abc");
            Assert.That(status!.State, Is.EqualTo(GogDownloadState.Completed));
            Assert.That(status.CompletedAt, Is.Not.Null);
        }

        [Test]
        public void MarkFailed_SetsStateAndReason()
        {
            _tracker.Start("abc", "Game", "file.exe", "/tmp/file.exe", 1000);
            _tracker.MarkFailed("abc", "Network error");

            var status = _tracker.Get("abc");
            Assert.That(status!.State, Is.EqualTo(GogDownloadState.Failed));
            Assert.That(status.ErrorMessage, Is.EqualTo("Network error"));
        }

        [Test]
        public void Remove_DeletesEntry()
        {
            _tracker.Start("abc", "Game", "file.exe", "/tmp/file.exe", 1000);
            _tracker.MarkCompleted("abc");
            _tracker.Remove("abc");

            Assert.That(_tracker.Get("abc"), Is.Null);
        }

        [Test]
        public void GetAll_ReturnsAllEntries()
        {
            _tracker.Start("a", "Game A", "a.exe", "/tmp/a.exe", 100);
            _tracker.Start("b", "Game B", "b.exe", "/tmp/b.exe", 200);

            var all = _tracker.GetAll();
            Assert.That(all.Count, Is.EqualTo(2));
        }

        [Test]
        public void Get_NonExistent_ReturnsNull()
        {
            Assert.That(_tracker.Get("nonexistent"), Is.Null);
        }

        [Test]
        public void ProgressPercent_ZeroTotal_ReturnsZero()
        {
            _tracker.Start("abc", "Game", "file.exe", "/tmp/file.exe", null);
            _tracker.UpdateProgress("abc", 500);

            var status = _tracker.Get("abc");
            Assert.That(status!.ProgressPercent, Is.EqualTo(0.0));
        }

        // The Status page's remove on a running download cancels it. The entry stays, still counting as running,
        // until the download task has deleted its partial file and removes it.
        [Test]
        public void Remove_RunningDownload_OnlyCancelsIt()
        {
            var ct = _tracker.Start("abc", "Game", "file.exe", "/tmp/file.exe", 1000);

            _tracker.Remove("abc");

            Assert.That(ct.IsCancellationRequested, Is.True);
            Assert.That(_tracker.Get("abc")!.State, Is.EqualTo(GogDownloadState.Downloading));

            // what the task does after its cleanup
            _tracker.MarkFailed("abc", "Download cancelled");
            _tracker.Remove("abc");
            Assert.That(_tracker.Get("abc"), Is.Null);
        }

        // Registered before the response headers: a failure then still shows, the size follows with the headers
        [Test]
        public void TryStart_UnknownTotal_ShowsFailureAndTakesTheSizeLater()
        {
            Assert.That(_tracker.TryStart("a", "1:/downlink/a", "Game", "file.exe", "/tmp/file.exe", null, out _), Is.True);
            var status = _tracker.Get("a")!;
            Assert.That((status.State, status.TotalBytes, status.ProgressPercent), Is.EqualTo((GogDownloadState.Downloading, 0L, 0.0)));

            _tracker.SetFile("a", "file2.exe", "/tmp/file2.exe", 1000);
            _tracker.UpdateProgress("a", 250);
            Assert.That((status.FileName, status.FilePath, status.TotalBytes, status.ProgressPercent), Is.EqualTo(("file2.exe", "/tmp/file2.exe", 1000L, 25.0)));

            Assert.That(_tracker.TryStart("b", "1:/downlink/b", "Game", "other.exe", "/tmp/other.exe", null, out _), Is.True);
            _tracker.MarkFailed("b", "connection refused");
            Assert.That(_tracker.Get("b")!.State, Is.EqualTo(GogDownloadState.Failed));
        }

        // The same GOG file of the same game is one download, whatever file name the headers gave it
        [Test]
        public void TryStart_SameSourceWhileDownloading_IsRefused_EvenAfterTheFileWasRenamed()
        {
            Assert.That(_tracker.TryStart("a", "1:/downlink/en", "Game", "Game", "/tmp/Game", null, out _), Is.True);
            _tracker.SetFile("a", "Game.exe", "/tmp/Game.exe", 1000);

            Assert.That(_tracker.TryStart("b", "1:/downlink/en", "Game", "Game", "/tmp/Game", null, out _), Is.False);
            Assert.That(_tracker.Get("b"), Is.Null);
        }

        // Two installers of one game share a name (languages): the path alone is no duplicate
        [Test]
        public void TryStart_OtherSourceWithTheSamePath_IsAccepted()
        {
            Assert.That(_tracker.TryStart("a", "1:/downlink/en", "Game", "Game.exe", "/tmp/Game.exe", null, out _), Is.True);

            Assert.That(_tracker.TryStart("b", "1:/downlink/de", "Game", "Game.exe", "/tmp/Game.exe", null, out _), Is.True);
            Assert.That(_tracker.TryStart("c", "2:/downlink/en", "Other", "Game.exe", "/tmp/Game.exe", null, out _), Is.True);
        }

        [TestCase("completed")]
        [TestCase("failed")]
        public void TryStart_AfterTheDownloadEnded_IsAccepted(string end)
        {
            _tracker.TryStart("a", "1:/downlink/en", "Game", "Game.exe", "/tmp/Game.exe", null, out _);
            if (end == "completed") _tracker.MarkCompleted("a");
            else _tracker.MarkFailed("a", "boom");

            Assert.That(_tracker.IsDownloading("1:/downlink/en"), Is.False);
            Assert.That(_tracker.TryStart("b", "1:/downlink/en", "Game", "Game.exe", "/tmp/Game.exe", null, out _), Is.True);
        }

        // Cancelled and restarted at once: the restart waits until the cancelled task has cleaned up
        [Test]
        public void TryStart_AfterCancel_WaitsForTheCleanup()
        {
            _tracker.TryStart("a", "1:/downlink/en", "Game", "Game.exe", "/tmp/Game.exe", null, out var ct);
            _tracker.Remove("a");

            Assert.That(ct.IsCancellationRequested, Is.True);
            Assert.That(_tracker.TryStart("b", "1:/downlink/en", "Game", "Game.exe", "/tmp/Game.exe", null, out _), Is.False);

            _tracker.MarkFailed("a", "Download cancelled");
            _tracker.Remove("a");
            Assert.That(_tracker.TryStart("c", "1:/downlink/en", "Game", "Game.exe", "/tmp/Game.exe", null, out _), Is.True);
        }

        // The Status page removes finished rows too: that must not hit a disposed token source
        [Test]
        public void Remove_AfterCompletionOrFailure_RemovesWithoutThrowing()
        {
            _tracker.Start("done", "Game", "a.exe", "/tmp/a.exe", 1000);
            _tracker.Start("failed", "Game", "b.exe", "/tmp/b.exe", 1000);
            _tracker.MarkCompleted("done");
            _tracker.MarkFailed("failed", "boom");

            Assert.DoesNotThrow(() => _tracker.Remove("done"));
            Assert.DoesNotThrow(() => _tracker.Remove("failed"));
            Assert.DoesNotThrow(() => _tracker.Remove("done"));
            Assert.That(_tracker.GetAll(), Is.Empty);
        }
    }
}
