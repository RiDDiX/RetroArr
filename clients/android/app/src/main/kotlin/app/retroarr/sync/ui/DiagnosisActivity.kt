package app.retroarr.sync.ui

import android.content.ClipData
import android.content.ClipboardManager
import android.os.Build
import android.os.Bundle
import android.view.WindowManager
import android.widget.Toast
import app.retroarr.sync.R
import app.retroarr.sync.StopSignal
import app.retroarr.sync.SyncException
import app.retroarr.sync.store.RunState

/** A text for a bug report. */
class DiagnosisActivity : Page(R.string.diagnosis) {
    private var test: StopSignal? = null

    override fun onCreate(state: Bundle?) {
        super.onCreate(state)
        isBusy = true
        local({ Diagnosis(this, graph).text() }) { report ->
            isBusy = false
            build(report)
        }
    }

    /** A sync the user starts on another screen must not wait for the test. */
    override fun onStop() {
        test?.stop(StopSignal.Reason.CANCELLED)
        super.onStop()
    }

    private fun build(report: String, result: String? = null) = show {
        text(getString(R.string.diagnosis_help), R.color.text_soft)
        button(R.string.copy, primary = true) { copy(listOfNotNull(report, result).joinToString("\n")) }
        text(getString(R.string.storage_test_help), R.color.text_soft)
        button(R.string.storage_test) { if (test == null) test(report) }
        if (result != null) text(result)
        text(report).setTextIsSelectable(false)
    }

    private fun test(report: String) {
        if (graph.control.state == RunState.RUNNING || graph.control.state == RunState.SCHEDULED) {
            Toast.makeText(this, R.string.storage_test_later, Toast.LENGTH_LONG).show()
            return
        }
        val stop = StopSignal()
        setTest(stop)
        val failed = { e: SyncException ->
            setTest(null)
            complain(e)
        }
        remote({ graph.control.alone { Diagnosis(this, graph).storageTest(stop) } }, failed) { result ->
            setTest(null)
            build(report, result)
        }
    }

    private fun setTest(new: StopSignal?) {
        test = new
        isBusy = new != null
        val flag = WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON
        if (new != null) window.addFlags(flag) else window.clearFlags(flag)
    }

    private fun copy(report: String) {
        getSystemService(ClipboardManager::class.java).setPrimaryClip(ClipData.newPlainText(getString(R.string.diagnosis), report))
        // Newer versions say so themselves.
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU) Toast.makeText(this, R.string.copied, Toast.LENGTH_SHORT).show()
    }
}
