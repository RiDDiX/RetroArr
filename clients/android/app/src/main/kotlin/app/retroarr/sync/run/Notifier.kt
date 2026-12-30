package app.retroarr.sync.run

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.graphics.drawable.Icon
import app.retroarr.sync.R
import app.retroarr.sync.store.QueueEntry
import app.retroarr.sync.store.RunState
import app.retroarr.sync.store.Settings
import app.retroarr.sync.sync.Progress
import app.retroarr.sync.ui.MainActivity
import app.retroarr.sync.ui.Texts

/** The notification of a run, and the one with its result. Without the permission Android just doesn't show them. */
class Notifier(private val context: Context) {
    private val manager = context.getSystemService(NotificationManager::class.java)
    private val texts = Texts(context)

    init {
        channel(RUNNING_CHANNEL, R.string.channel_running, NotificationManager.IMPORTANCE_LOW)
        channel(RESULT_CHANNEL, R.string.channel_result, NotificationManager.IMPORTANCE_DEFAULT)
    }

    private fun channel(id: String, name: Int, importance: Int) =
        manager.createNotificationChannel(NotificationChannel(id, context.getString(name), importance))

    fun running(progress: Progress?): Notification = builder(RUNNING_CHANNEL)
        .setContentTitle(texts.work(progress))
        .setContentText(progress?.let(texts::overall))
        .setProgress(100, progress?.allPercent ?: 0, progress == null || progress.allBytes == 0L)
        .setCategory(Notification.CATEGORY_PROGRESS)
        .setOngoing(true)
        .setOnlyAlertOnce(true)
        .addAction(action(R.string.pause, StopReceiver.PAUSE))
        .addAction(action(R.string.cancel, StopReceiver.CANCEL))
        .build()

    fun update(progress: Progress?) {
        if (progress != null) manager.notify(RUNNING, running(progress))
    }

    fun result(settings: Settings, entries: List<QueueEntry>) {
        // The user has just pressed a button for these two.
        if (settings.runState == RunState.PAUSED || settings.runState == RunState.CANCELLED) return
        val text = texts.run(settings.runState, settings.runProblem, settings.runDetail) + "\n" + texts.counts(entries)
        manager.notify(
            RESULT,
            builder(RESULT_CHANNEL)
                .setContentTitle(context.getString(R.string.app_name))
                .setContentText(text)
                .setStyle(Notification.BigTextStyle().bigText(text))
                .setAutoCancel(true)
                .build(),
        )
    }

    fun clearResult() = manager.cancel(RESULT)

    private fun builder(channel: String) = Notification.Builder(context, channel)
        .setSmallIcon(R.drawable.ic_sync)
        .setColor(context.getColor(R.color.accent))
        .setContentIntent(
            PendingIntent.getActivity(
                context, 0,
                Intent(context, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP),
                PendingIntent.FLAG_IMMUTABLE,
            ),
        )

    private fun action(title: Int, action: String): Notification.Action {
        val intent = Intent(context, StopReceiver::class.java).setAction(action)
        return Notification.Action.Builder(
            Icon.createWithResource(context, R.drawable.ic_sync),
            context.getString(title),
            PendingIntent.getBroadcast(context, 0, intent, PendingIntent.FLAG_IMMUTABLE),
        ).build()
    }

    companion object {
        const val RUNNING = 1
        private const val RESULT = 2
        private const val RUNNING_CHANNEL = "running"
        private const val RESULT_CHANNEL = "result"
    }
}
