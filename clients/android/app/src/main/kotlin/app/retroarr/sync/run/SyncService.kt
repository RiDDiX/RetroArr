package app.retroarr.sync.run

import android.annotation.SuppressLint
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.net.wifi.WifiManager
import android.os.Build
import android.os.IBinder
import android.os.PowerManager
import app.retroarr.sync.StopSignal
import app.retroarr.sync.graph
import app.retroarr.sync.sync.ProgressHub

/** Keeps a run alive up to Android 13. */
class SyncService : Service() {
    private lateinit var notifier: Notifier
    private var run: StopSignal? = null
    private var wakeLock: PowerManager.WakeLock? = null
    private var wifiLock: WifiManager.WifiLock? = null
    private val show = ProgressHub.Listener { notifier.update(it) }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        notifier = Notifier(this)
        try {
            val notification = notifier.running(graph.progress.progress)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                startForeground(Notifier.RUNNING, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC)
            } else {
                startForeground(Notifier.RUNNING, notification)
            }
        } catch (e: IllegalStateException) {
            // Android 12 and newer can refuse this when it starts the service again after the process was killed.
            graph.control.refused()
            stopSelf()
            return START_NOT_STICKY
        }
        if (run == null) begin()
        return START_STICKY
    }

    private fun begin() {
        keepAwake()
        graph.progress.add(show)
        run = graph.control.run {
            graph.progress.remove(show)
            letSleep()
            stopForeground(STOP_FOREGROUND_REMOVE)
            stopSelf()
        }
    }

    override fun onDestroy() {
        graph.progress.remove(show)
        run?.stop(StopSignal.Reason.INTERRUPTED)
        letSleep()
        super.onDestroy()
    }

    // The run has an end, and so has the lock: every wait in it is limited.
    @SuppressLint("WakelockTimeout")
    private fun keepAwake() {
        val name = "RetroArrSync:run"
        wakeLock = getSystemService(PowerManager::class.java)
            .newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, name).also { it.acquire() }
        @Suppress("DEPRECATION")
        wifiLock = applicationContext.getSystemService(WifiManager::class.java)
            .createWifiLock(WifiManager.WIFI_MODE_FULL_HIGH_PERF, name).also { it.acquire() }
    }

    private fun letSleep() {
        wifiLock?.release()
        wifiLock = null
        wakeLock?.release()
        wakeLock = null
    }

    companion object {
        fun start(context: Context): Boolean = try {
            context.startForegroundService(Intent(context, SyncService::class.java))
            true
        } catch (e: IllegalStateException) {
            false
        }
    }
}
