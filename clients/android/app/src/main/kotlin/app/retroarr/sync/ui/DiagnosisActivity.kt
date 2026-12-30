package app.retroarr.sync.ui

import android.content.ClipData
import android.content.ClipboardManager
import android.os.Build
import android.os.Bundle
import android.widget.Toast
import app.retroarr.sync.R

/** A text for a bug report. */
class DiagnosisActivity : Page(R.string.diagnosis) {

    override fun onCreate(state: Bundle?) {
        super.onCreate(state)
        isBusy = true
        local({ Diagnosis(this, graph).text() }) { report ->
            isBusy = false
            show {
                text(getString(R.string.diagnosis_help), R.color.text_soft)
                button(R.string.copy, primary = true) { copy(report) }
                text(report).setTextIsSelectable(false)
            }
        }
    }

    private fun copy(report: String) {
        getSystemService(ClipboardManager::class.java).setPrimaryClip(ClipData.newPlainText(getString(R.string.diagnosis), report))
        // Newer versions say so themselves.
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU) Toast.makeText(this, R.string.copied, Toast.LENGTH_SHORT).show()
    }
}
