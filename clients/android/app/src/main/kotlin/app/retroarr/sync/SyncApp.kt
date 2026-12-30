package app.retroarr.sync

import android.app.Application
import android.content.Context

class SyncApp : Application() {
    lateinit var graph: Graph

    override fun onCreate() {
        super.onCreate()
        graph = Graph(this)
    }
}

val Context.graph get() = (applicationContext as SyncApp).graph
