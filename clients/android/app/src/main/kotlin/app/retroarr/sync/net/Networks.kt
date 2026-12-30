package app.retroarr.sync.net

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities.TRANSPORT_ETHERNET
import android.net.NetworkCapabilities.TRANSPORT_WIFI
import app.retroarr.sync.Problem
import app.retroarr.sync.SyncException

/**
 * Looks at the network Android uses by default. It is not asked for internet access: a Wi-Fi without it reaches a
 * server at home just as well. A VPN also lists the network below it.
 */
class Networks(context: Context) {
    private val manager = context.getSystemService(ConnectivityManager::class.java)

    fun problem(anyNetwork: Boolean): Problem? {
        val capabilities = manager.getNetworkCapabilities(manager.activeNetwork) ?: return Problem.OFFLINE
        val local = capabilities.hasTransport(TRANSPORT_WIFI) || capabilities.hasTransport(TRANSPORT_ETHERNET)
        return if (local || anyNetwork) null else Problem.WRONG_NETWORK
    }

    fun check(anyNetwork: Boolean) {
        problem(anyNetwork)?.let { throw SyncException(it) }
    }
}
