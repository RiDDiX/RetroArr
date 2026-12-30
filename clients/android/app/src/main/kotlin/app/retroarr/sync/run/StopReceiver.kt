package app.retroarr.sync.run

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import app.retroarr.sync.graph

/** The buttons of the notification. */
class StopReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        when (intent.action) {
            PAUSE -> context.graph.control.pause()
            CANCEL -> context.graph.control.cancel()
        }
    }

    companion object {
        const val PAUSE = "app.retroarr.sync.PAUSE"
        const val CANCEL = "app.retroarr.sync.CANCEL"
    }
}
