package app.retroarr.sync

import android.app.Notification
import android.app.NotificationManager
import android.app.job.JobInfo
import android.app.job.JobParameters
import android.app.job.JobScheduler
import android.content.Intent
import android.net.NetworkCapabilities
import android.os.Looper
import app.retroarr.sync.run.SyncJobService
import app.retroarr.sync.run.SyncService
import app.retroarr.sync.store.QueueStatus.INSTALLED
import app.retroarr.sync.store.QueueStatus.WAITING
import app.retroarr.sync.store.RunState
import app.retroarr.sync.sync.Progress
import app.retroarr.sync.sync.Work
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Robolectric
import org.robolectric.RobolectricTestRunner
import org.robolectric.Shadows.shadowOf
import org.robolectric.android.controller.ServiceController
import org.robolectric.annotation.Config
import org.robolectric.shadow.api.Shadow
import java.util.concurrent.TimeUnit

/** The queue in the hands of Android's services. */
@RunWith(RobolectricTestRunner::class)
class RunTest {
    @get:Rule
    val device = TestDevice()

    private val control get() = device.graph.control
    private val app get() = shadowOf(device.context as SyncApp)
    private val notifications get() = shadowOf(device.context.getSystemService(NotificationManager::class.java))
    private val jobs get() = device.context.getSystemService(JobScheduler::class.java)

    private fun prepare(size: Int = 1_000) {
        device.server.games += TestGame(1, "One", "gb", TestFile("One.gb", content("one", size)))
        device.server.games += TestGame(2, "Two", "gb", TestFile("Two.gb", content("two", size)))
        device.refresh()
        device.choose()
    }

    private fun waitFor(state: RunState) {
        val end = System.nanoTime() + TimeUnit.SECONDS.toNanos(20)
        while (control.state != state) {
            assertTrue("${control.state} instead of $state", System.nanoTime() < end)
            shadowOf(Looper.getMainLooper()).idle()
            Thread.sleep(5)
        }
        shadowOf(Looper.getMainLooper()).idle()
    }

    /** Holds the first download until the returned function is called. */
    private fun holdDownload(): () -> Unit {
        val gate = java.util.concurrent.CountDownLatch(1)
        device.server.intercept = { if ("/files/" in it.target) gate.await(20, TimeUnit.SECONDS); null }
        return { gate.countDown() }
    }

    private fun startedService(): ServiceController<SyncService> {
        val intent = app.nextStartedService
        assertEquals(SyncService::class.java.name, intent.component!!.className)
        return Robolectric.buildService(SyncService::class.java, intent).create().startCommand(0, 1)
    }

    @Test
    fun `a service in the foreground up to Android 13`() {
        prepare()
        control.start()
        val service = shadowOf(startedService().get())
        val notification = service.lastForegroundNotification
        assertEquals(listOf("Pause", "Cancel"), notification.actions.map { it.title.toString() })
        assertTrue(notification.flags and Notification.FLAG_ONGOING_EVENT != 0)

        waitFor(RunState.FINISHED)
        assertEquals(setOf(INSTALLED), device.graph.queue.entries().map { it.status }.toSet())
        assertTrue(service.isStoppedBySelf)
        assertTrue(service.isForegroundStopped)
        // Nobody was looking, so there is a result to read.
        val result = notifications.allNotifications.single()
        assertEquals("Sync finished.\n2 installed", result.extras.getCharSequence(Notification.EXTRA_TEXT).toString())
        control.screens++
        assertEquals(0, notifications.allNotifications.size)
        control.screens--
    }

    @Test
    fun `pause and cancel from the notification`() {
        prepare()
        for ((title, state) in listOf("Pause" to RunState.PAUSED, "Cancel" to RunState.CANCELLED)) {
            val release = holdDownload()
            control.start()
            val service = startedService()
            waitFor(RunState.RUNNING)
            val action = shadowOf(service.get()).lastForegroundNotification.actions.single { it.title == title }
            action.actionIntent.send()
            waitFor(state)
            release()
            assertEquals(setOf(WAITING), device.graph.queue.entries().map { it.status }.toSet())
            assertEquals(0, notifications.allNotifications.size)
        }
        device.server.intercept = { null }
        control.start()
        startedService()
        waitFor(RunState.FINISHED)
    }

    @Test
    fun `a service that Android ends leaves an interrupted run`() {
        prepare()
        val release = holdDownload()
        control.start()
        val service = startedService()
        waitFor(RunState.RUNNING)
        service.destroy()
        release()
        waitFor(RunState.INTERRUPTED)
        assertEquals(setOf(WAITING), device.graph.queue.entries().map { it.status }.toSet())
    }

    @Test
    fun `after a kill the run shows as interrupted and goes on`() {
        prepare()
        device.graph.settings.setRun(RunState.RUNNING)
        device.restart()
        assertEquals(RunState.INTERRUPTED, control.state)
        // Android starts the service again, without an intent.
        Robolectric.buildService(SyncService::class.java, null as Intent?).create().get().onStartCommand(null, 0, 1)
        waitFor(RunState.FINISHED)
        assertEquals(2, device.files().size)
    }

    @Test
    @Config(sdk = [36])
    fun `a transfer job from Android 14 on`() {
        prepare()
        control.start(2_000)
        assertNull(app.nextStartedService)
        val job = jobs.allPendingJobs.single()
        assertEquals(SyncJobService::class.java.name, job.service.className)
        assertTrue(job.isUserInitiated)
        assertEquals(2_000, job.estimatedNetworkDownloadBytes)
        val network = job.requiredNetwork!!
        assertTrue(network.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) && network.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET))
        assertFalse(network.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR))
        // A server at home needs no internet, and a VPN is fine too.
        for (demand in listOf(NetworkCapabilities.NET_CAPABILITY_INTERNET, NetworkCapabilities.NET_CAPABILITY_NOT_VPN)) {
            assertFalse(network.hasCapability(demand))
        }
        assertEquals(RunState.SCHEDULED, control.state)

        control.cancel()
        assertEquals(0, jobs.allPendingJobs.size)
        assertEquals(RunState.CANCELLED, control.state)

        device.graph.settings.anyNetwork = true
        control.start()
        val any = jobs.allPendingJobs.single()
        assertEquals(JobInfo.NETWORK_BYTES_UNKNOWN.toLong(), any.estimatedNetworkDownloadBytes)
        assertFalse(any.requiredNetwork!!.hasTransport(NetworkCapabilities.TRANSPORT_WIFI))
        assertNotNull(jobs.getPendingJob(any.id))
    }

    @Test
    fun `what a killed run left in the folders is settled without a sync`() {
        prepare()
        device.card.after = { if (it.startsWith("create .retroarr")) throw IllegalAccessError("killed") }
        try {
            device.run()
        } catch (e: IllegalAccessError) {
            // As if the process had ended here.
        }
        device.card.after = {}
        device.restart()
        assertEquals(1, device.files().size)
        var settled = 0
        control.settle { settled++ }
        val end = System.nanoTime() + TimeUnit.SECONDS.toNanos(20)
        while (settled == 0 && System.nanoTime() < end) {
            Thread.sleep(5)
            shadowOf(Looper.getMainLooper()).idle()
        }
        assertEquals(emptyMap<String, String>(), device.files())
        assertEquals(0, device.graph.journal.open().size)
    }

    @Test
    fun `a full storage does not end the app at the start`() {
        prepare()
        device.card.after = { if (it.startsWith("create .retroarr")) throw IllegalAccessError("killed") }
        try {
            device.run()
        } catch (e: IllegalAccessError) {
            // As if the process had ended here.
        }
        device.card.after = {}
        device.restart()
        val database = device.graph.database
        database.change("CREATE TRIGGER full BEFORE UPDATE ON publication_file BEGIN SELECT RAISE(ABORT, 'full'); END")
        val deleted = java.util.concurrent.CountDownLatch(1)
        device.card.after = { deleted.countDown() }
        var uncaught: Throwable? = null
        val handler = Thread.getDefaultUncaughtExceptionHandler()
        Thread.setDefaultUncaughtExceptionHandler { _, e -> uncaught = e }
        try {
            control.settle {}
            assertTrue(deleted.await(20, TimeUnit.SECONDS))
            Thread.sleep(500)
        } finally {
            Thread.setDefaultUncaughtExceptionHandler(handler)
        }
        assertNull(uncaught)
        assertEquals(1, device.graph.journal.open().size)
    }

    /** Android stops the job of a run, and has already put it into its queue again. */
    @Test
    @Config(sdk = [36])
    fun `a cancelled run does not start again with the next network`() {
        prepare()
        for ((end, state) in listOf(control::pause to RunState.PAUSED, control::cancel to RunState.CANCELLED)) {
            val release = holdDownload()
            control.start()
            val run = control.run {}
            waitFor(RunState.RUNNING)
            run.stop(StopSignal.Reason.INTERRUPTED)
            end()
            release()
            waitFor(state)
            assertEquals(0, jobs.allPendingJobs.size)
        }
    }

    @Test
    @Config(sdk = [36])
    fun `a cancel counts that comes while a run is ending`() {
        prepare()
        for ((end, state) in listOf(control::pause to RunState.PAUSED, control::cancel to RunState.CANCELLED)) {
            val release = holdDownload()
            control.start()
            val run = control.run {}
            waitFor(RunState.RUNNING)
            run.stop(StopSignal.Reason.INTERRUPTED)
            release()
            val limit = System.nanoTime() + TimeUnit.SECONDS.toNanos(20)
            while (device.graph.settings.runState != RunState.INTERRUPTED && System.nanoTime() < limit) Thread.sleep(5)
            assertEquals(RunState.INTERRUPTED, device.graph.settings.runState)
            end()
            waitFor(state)
            assertEquals(0, jobs.allPendingJobs.size)
        }
    }

    /** Android starts the job again before the run it stopped has come to its end. */
    @Test
    @Config(sdk = [36])
    fun `a cancel also counts for the run that follows`() {
        prepare()
        for ((end, state) in listOf(control::pause to RunState.PAUSED, control::cancel to RunState.CANCELLED)) {
            val release = holdDownload()
            control.start()
            val first = control.run {}
            waitFor(RunState.RUNNING)
            end()
            first.stop(StopSignal.Reason.INTERRUPTED)
            val second = control.run {}
            release()
            waitFor(state)
            assertEquals(first.reason, second.reason)
            assertEquals(0, jobs.allPendingJobs.size)
            assertEquals(0, notifications.allNotifications.size)
        }
    }

    @Test
    @Config(sdk = [36])
    fun `a network setting changed during a run counts for the job that waits after it`() {
        prepare()
        fun needsWifi() = jobs.allPendingJobs.single().requiredNetwork!!.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)
        for (isVisible in listOf(true, false)) {
            device.graph.settings.anyNetwork = false
            val release = holdDownload()
            control.start()
            if (isVisible) control.screens++
            val run = control.run {}
            waitFor(RunState.RUNNING)
            device.graph.settings.anyNetwork = true
            control.replan()
            assertTrue(needsWifi())
            run.stop(StopSignal.Reason.INTERRUPTED)
            release()
            waitFor(RunState.SCHEDULED)
            // Android only takes the job while the user can see the app.
            assertEquals(!isVisible, needsWifi())
            if (!isVisible) control.screens++
            control.replan()
            assertFalse(needsWifi())
            control.screens--
            control.cancel()
        }
    }

    @Test
    @Config(sdk = [36])
    fun `the notification does not come back after Android has stopped the job`() {
        prepare()
        val release = holdDownload()
        control.start()
        val service = Robolectric.buildService(SyncJobService::class.java).create()
        val params = Shadow.newInstanceOf(JobParameters::class.java)
        service.get().onStartJob(params)
        waitFor(RunState.RUNNING)
        service.get().onStopJob(params)
        device.context.getSystemService(NotificationManager::class.java).cancelAll()
        device.graph.progress.set(Progress(Work.RECONNECTING))
        shadowOf(Looper.getMainLooper()).idle()
        assertEquals(0, notifications.allNotifications.size)
        release()
        waitFor(RunState.SCHEDULED)
    }

    @Test
    @Config(sdk = [36])
    fun `a gap in the network is no result, a real end is`() {
        prepare()
        val release = holdDownload()
        control.start()
        val run = control.run {}
        waitFor(RunState.RUNNING)
        run.stop(StopSignal.Reason.INTERRUPTED)
        release()
        waitFor(RunState.SCHEDULED)
        assertEquals(0, notifications.allNotifications.size)

        device.server.revoked = true
        control.run {}
        val end = System.nanoTime() + TimeUnit.SECONDS.toNanos(20)
        while (notifications.allNotifications.isEmpty() && System.nanoTime() < end) {
            shadowOf(Looper.getMainLooper()).idle()
            Thread.sleep(5)
        }
        assertEquals(1, notifications.allNotifications.size)
    }
}
