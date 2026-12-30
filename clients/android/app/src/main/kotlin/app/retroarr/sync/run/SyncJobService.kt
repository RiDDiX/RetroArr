package app.retroarr.sync.run

import android.annotation.SuppressLint
import android.annotation.TargetApi
import android.app.job.JobInfo
import android.app.job.JobParameters
import android.app.job.JobScheduler
import android.app.job.JobService
import android.content.ComponentName
import android.content.Context
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.os.Build
import app.retroarr.sync.StopSignal
import app.retroarr.sync.graph
import app.retroarr.sync.sync.ProgressHub

/** Keeps a run alive on Android 14 and newer: a data transfer the user started. */
@SuppressLint("UseRequiresApi") // That one is in AndroidX.
@TargetApi(Build.VERSION_CODES.UPSIDE_DOWN_CAKE)
class SyncJobService : JobService() {
    private val notifier by lazy { Notifier(this) }
    private val show = ProgressHub.Listener { notifier.update(it) }
    private var run: StopSignal? = null

    override fun onStartJob(params: JobParameters): Boolean {
        val notification = notifier.running(graph.progress.progress)
        setNotification(params, Notifier.RUNNING, notification, JOB_END_NOTIFICATION_POLICY_REMOVE)
        graph.progress.add(show)
        run = graph.control.run { jobFinished(params, false) }
        return true
    }

    /** The network is gone, for example. Android starts the job again when it is back. */
    override fun onStopJob(params: JobParameters): Boolean {
        // Android removes the notification now. A late announcement would bring it back for good.
        graph.progress.remove(show)
        run?.stop(StopSignal.Reason.INTERRUPTED)
        return true
    }

    override fun onDestroy() {
        graph.progress.remove(show)
        super.onDestroy()
    }

    companion object {
        private const val ID = 1

        /**
         * Android doesn't start a job at all if its estimate can't be met in twelve hours. A run that takes longer is
         * stopped and started again, which costs nothing.
         */
        private const val MOST_BYTES = 20L shl 30

        fun schedule(context: Context, anyNetwork: Boolean, bytes: Long?): Boolean {
            // Without the usual demand for internet access, the server can be in a network that has none.
            val network = NetworkRequest.Builder().clearCapabilities()
            if (!anyNetwork) {
                network.addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
                network.addTransportType(NetworkCapabilities.TRANSPORT_ETHERNET)
            }
            val unknown = JobInfo.NETWORK_BYTES_UNKNOWN.toLong()
            val job = JobInfo.Builder(ID, ComponentName(context, SyncJobService::class.java))
                .setUserInitiated(true)
                .setRequiredNetwork(network.build())
                .setEstimatedNetworkBytes(bytes?.coerceAtMost(MOST_BYTES) ?: unknown, unknown)
                .build()
            return scheduler(context).schedule(job) == JobScheduler.RESULT_SUCCESS
        }

        fun isPending(context: Context) = scheduler(context).getPendingJob(ID) != null

        /** What the waiting job asks for, null without one. */
        fun needsWifi(context: Context) =
            scheduler(context).getPendingJob(ID)?.requiredNetwork?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)

        fun cancel(context: Context) = scheduler(context).cancel(ID)

        private fun scheduler(context: Context) = context.getSystemService(JobScheduler::class.java)
    }
}
